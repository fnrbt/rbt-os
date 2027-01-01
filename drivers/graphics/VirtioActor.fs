module Actor

open VirtioGpuWire
open GpuVirtio
module D = DriverDevice

// Command scratch belongs to this device instance. Offsets below are dwords
// following virtio_gpu_ctrl_hdr. Cleared padding is part of the device ABI.
let private encode op (a: int[]) (p: int[]) =
    for i = 0 to p.Length - 1 do p.[i] <- 0
    let id = a.[0]
    let cubeTarget = 4 // PIPE_TEXTURE_CUBE, the seam's RENDER_TARGET_CUBE
    if op = displayInfo then header 0x100 24 0 0
    elif op = createSurface then
        p.[0] <- id
        p.[1] <- 1 // B8G8R8A8_UNORM
        p.[2] <- a.[1]
        p.[3] <- a.[2]
        header 0x101 40 0 0
    elif op = attach then
        p.[0] <- id
        p.[1] <- 1
        p.[4] <- a.[1]
        header 0x106 48 0 0
    elif op = scanout then
        p.[2] <- a.[1]
        p.[3] <- a.[2]
        p.[5] <- id
        header 0x103 48 0 0
    elif op = release then
        p.[0] <- id
        header 0x102 32 0 0
    elif op = detachBacking then
        p.[0] <- id
        header 0x107 32 0 0
    elif op = transfer || op = flush then
        for i = 0 to 3 do p.[i] <- a.[i + 1]
        if op = flush then
            p.[4] <- id
            header 0x104 48 0 0
        else
            let offset = int64 a.[2] * int64 a.[5] + int64 a.[1] * 4L
            p.[4] <- int offset
            p.[5] <- int (offset >>> 32)
            p.[6] <- id
            header 0x105 56 1 0
    elif op = capsetInfo then
        p.[0] <- id
        header 0x108 32 0 0
    elif op = capset then
        p.[0] <- id
        p.[1] <- a.[1]
        header 0x109 32 0 0
    elif op = createContext then
        p.[0] <- 3
        p.[1] <- a.[1]
        p.[2] <- 0x544252
        header 0x200 96 0 id
    elif op = destroyContext then header 0x201 24 0 id
    elif op = createResource then
        for i = 0 to 5 do p.[i] <- a.[i]
        p.[6] <- 1
        p.[7] <- if a.[1] = cubeTarget then 6 else 1 // array_size
        // Enable full hardware mipmap pyramid for power-of-2 sampled 2D RGBA8/BGRA8 textures.
        if a.[1] = 2 && (a.[2] = 1 || a.[2] = 67) && (a.[3] &&& 0xA) = 0xA &&
           a.[4] >= 2 && a.[5] >= 2 && (a.[4] &&& (a.[4] - 1)) = 0 && (a.[5] &&& (a.[5] - 1)) = 0 then
            let mutable m = if a.[4] > a.[5] then a.[4] else a.[5]
            let mutable lastLevel = 0
            while m > 1 do
                m <- m >>> 1
                lastLevel <- lastLevel + 1
            p.[8] <- lastLevel
        header 0x204 72 0 0
    elif op = bind || op = unbind then
        p.[0] <- id
        header (if op = bind then 0x202 else 0x203) 32 0 a.[1]
    elif op = readback && a.[1] = cubeTarget then 0 // cubes are never read back
    elif op = upload && a.[1] = cubeTarget then
        // One face: a.[2] is the side, a.[3] the face and a.[4] the bytes of one face.
        let offset = int64 a.[3] * int64 a.[4]
        p.[2] <- a.[3]
        p.[3] <- a.[2]
        p.[4] <- a.[2]
        p.[5] <- 1
        p.[6] <- int offset
        p.[7] <- int (offset >>> 32)
        p.[8] <- id
        p.[10] <- a.[2] * 4
        p.[11] <- a.[4]
        header 0x205 72 0 a.[5]
    elif op = upload || op = readback then
        let buffer = a.[1] = 0
        p.[3] <- if buffer then a.[4] else a.[2]
        p.[4] <- if buffer then 1 else a.[3]
        p.[5] <- 1
        p.[8] <- id
        p.[10] <- if buffer then a.[4] else a.[2] * 4
        p.[11] <- a.[4]
        header (if op = upload then 0x205 else 0x206) 72 (if op = upload then 0 else 1) a.[5]
    elif op = submit then
        p.[0] <- a.[0]
        header 0x207 32 0 a.[5]
    elif op = createBlob then
        p.[0] <- id
        p.[1] <- 2 // HOST3D
        p.[2] <- 1 // USE_MAPPABLE
        p.[6] <- 4096
        header 0x10c 56 0 2
    elif op = mapBlob then
        p.[0] <- id
        header 0x208 40 0 0
    elif op = unmapBlob then
        p.[0] <- id
        header 0x209 32 0 0
    elif op = venusVersion then
        let words = vgpuVenusVersionWords id
        p.[0] <- words.Length * 4
        for i = 0 to words.Length - 1 do p.[i + 2] <- words.[i]
        // Fence on Venus CPU timeline zero, not the GL timeline.
        header 0x207 (32 + words.Length * 4) 3 2
    else 0

let private valid w h = w >= 32 && w <= 8192 && h >= 32 && h <= 8192
let private fallback = 0x00c00400 // 1024 x 768, packed into 28 bits

let create () =
    let a = Array.zeroCreate<int> 6
    let p = Array.zeroCreate<int> 18
    let mutable flow = 0
    let mutable pending = 0
    let mutable dimensions = 0
    let mutable offered = 0
    let mutable gl = 0
    let mutable venus = false
    let mutable visible = false
    let mutable vk = 0
    let mutable created = false
    let mutable index = 0
    let mutable count = 0
    let mutable capId = 0
    let mutable request = 0
    let mutable response = 0
    let mutable expected = 0
    let mutable readIndex = -1
    let mutable uploadNeeded = false
    let mutable rendered = false

    let nextCapset () =
        index <- index + 1
        if index < count then capability index
        elif venus && visible then command createContext
        else D.finish 1

    let discovery status =
        if pending = D.read32 deviceConfig 12 then
            count <- if status > 0 && status <= 256 then status else 0
            index <- -1
            nextCapset ()
        elif D.kind pending = 11 then
            capId <- a.[0]
            let ver = vgpuCapsetVersion offered capId a.[1] a.[2]
            if status = 0x1102 && ver >= 0 then getCapset capId ver
            else nextCapset ()
        elif D.kind pending = 12 then
            if status = 0x1103 then
                if capId = 4 then venus <- a.[0] = 1 && a.[1] > 0 && a.[2] = 1
                elif capId > gl then gl <- capId
            nextCapset ()
        elif pending = command createContext then
            if status = ok then command createBlob else D.finish 1
        elif pending = command createBlob then
            created <- status = ok
            if created then command bind else command destroyContext
        elif pending = command bind then
            if status = ok then command mapBlob else command destroyContext
        elif pending = command mapBlob then
            if status = 0x1106 then clearReply else command unbind
        elif pending = clearReply then command venusVersion
        elif pending = command venusVersion then
            if status = ok then readReply else command unmapBlob
        elif pending = readReply then
            vk <- vgpuVenusReply a.[0] a.[1] a.[2] a.[3] a.[4]
            command unmapBlob
        else
            if status <> ok then vk <- 0
            if pending = command unmapBlob then command unbind
            elif pending = command unbind then command destroyContext
            elif pending = command destroyContext && created then command release
            else D.finish 1

    // Resource indices are local to this submission. The adapter lends the
    // validated stream and DMA slices, not arbitrary resource identifiers.
    let nextResource () =
        if index < count then resourceCommand createResource index
        else command submit

    let retireResource () =
        if index > 0 then
            index <- index - 1
            resourceCommand release index
        else D.finish (if rendered then 1 else 0)

    let renderStep status =
        let operation = D.operand pending &&& 255
        if operation = createContext then
            if status = ok then nextResource () else D.finish 0
        elif operation = destroyContext || operation = release then
            if status <> ok then rendered <- false
            retireResource ()
        elif status <> ok then command destroyContext
        elif operation = createResource then
            index <- index + 1
            uploadNeeded <- a.[0] &&& 2 <> 0
            resourceCommand (if a.[0] &&& 1 <> 0 then attach else bind) (index - 1)
        elif operation = attach then resourceCommand bind (index - 1)
        elif operation = bind && uploadNeeded then resourceCommand upload (index - 1)
        elif operation = bind || operation = upload then nextResource ()
        elif operation = submit && readIndex >= 0 then resourceCommand readback readIndex
        else
            rendered <- true
            command destroyContext

    let advance status =
        if flow = features then
            if D.kind pending = 1 && status >= 0 then
                offered <- status
                D.interrupt 0 // reserve MSI-X before queue_enable
            elif pending = D.interrupt 0 then D.queue 0
            elif pending = D.queue 0 && status >= 2 then D.enable 0
            elif pending = D.enable 0 && status = 1 then D.interrupt 1 // ensure a live route
            else D.finish 0
        elif flow = discover then discovery status
        elif flow = render then renderStep status
        elif flow = flushRegion || flow = scanResource then
            if status <> ok then D.finish 0
            elif pending = command flush then D.finish 1
            else command flush
        elif pending = D.read32 deviceConfig 0 then
            if status &&& 1 <> 0 then D.acknowledge deviceConfig 4 else D.finish 0
        elif pending = D.acknowledge deviceConfig 4 then command displayInfo
        elif pending = command displayInfo then
            if status <> displayReply then D.finish 0
            else
                dimensions <- if a.[2] <> 0 && valid a.[0] a.[1] then mode a.[0] a.[1] else 0
                if flow = checkDisplay then D.finish dimensions
                else
                    if dimensions = 0 then dimensions <- fallback
                    createMode dimensions
        elif D.kind pending = 15 then
            if status = ok then allocate dimensions
            elif flow = configure && status = 0x1201 && modeWidth dimensions * modeHeight dimensions > 1024 * 768 then
                dimensions <- fallback
                createMode dimensions
            else D.finish 0
        elif D.kind pending = 9 && status = 1 then command attach
        elif pending = command attach && status = ok then command scanout
        elif pending = command scanout && status = ok then publish dimensions
        elif D.kind pending = 10 then
            if flow = resize then command release else D.finish 1
        elif pending = command release then D.finish (if dimensions = 0 then 0 else 1)
        else
            dimensions <- 0 // failed allocation, attachment or scanout: roll back
            command release

    fun word ->
        let op = key word
        let v = value word
        let result =
            if op >= arg && op < read then
                a.[op - arg] <- v
                1
            elif op = read then p.[v]
            elif op = render then
                flow <- op
                count <- v
                index <- 0
                readIndex <- a.[0]
                rendered <- false
                pending <- command createContext
                pending
            elif op = features || op = configure || op = resize || op = checkDisplay ||
                 op = discover || op = flushRegion || op = scanResource then
                flow <- op
                pending <-
                    if op = features then D.negotiate 0x19
                    elif op = configure then command displayInfo
                    elif op = checkDisplay then D.read32 deviceConfig 0
                    elif op = resize then
                        dimensions <- v
                        createMode v
                    elif op = flushRegion then command transfer
                    elif op = scanResource then command scanout
                    else
                        gl <- 0
                        venus <- false
                        visible <- v <> 0
                        vk <- 0
                        if offered &&& 1 <> 0 then D.read32 deviceConfig 12 else D.finish 1
                pending
            elif op = resume then
                pending <- advance v
                pending
            elif op = capabilities then
                let init = if offered &&& 16 <> 0 then gl else 0
                init ||| (if gl > 0 then 256 else 0)
            elif op = version then vk
            elif op = validMode then
                if v <> 0 && valid a.[0] a.[1] then mode a.[0] a.[1] else 0
            elif op = descriptor then D.submit request response
            elif op = complete then
                let accepted = request > 0 && (v = expected || (v >= 0x1200 && v <= 0x1205))
                request <- 0
                response <- 0
                if accepted then 1 else 0
            elif op = present then
                // Every transfer of this immutable snapshot precedes any flush.
                // Bit 16 denotes flush, bit 17 retires the batch, bits 18+ retry.
                if v <> 0x1100 then
                    if a.[3] < 3 then (a.[3] + 1) <<< 18 else -1
                elif a.[0] + 1 < a.[1] then (a.[0] + 1) ||| (a.[2] <<< 16)
                elif a.[2] = 0 then 1 <<< 16
                else 1 <<< 17
            else
                let hdr = encode op a p
                request <- size hdr + (if op = submit then a.[0] else 0)
                expected <-
                    if op = displayInfo then displayReply
                    elif op = capsetInfo then 0x1102
                    elif op = capset then 0x1103
                    elif op = mapBlob then 0x1106
                    else ok
                response <-
                    if op = displayInfo then 408
                    elif op = capsetInfo then 40
                    elif op = capset then 24 + a.[2]
                    elif op = mapBlob then 32
                    else 24
                hdr
        reply result
