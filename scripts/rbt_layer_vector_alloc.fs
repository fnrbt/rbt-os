module RbtLayerVectorAlloc

open RbtLayerTest

// Compile the MSI API without programming an arbitrary device.
let vecTypeCheckOnly (b: Bdf) = msiProgram b (0x50 * 1<vector>) 0

let check () =
    let mutable vtBad = 0
    let mutable vtCount = 0
    let mutable vtLast = 0
    let mutable vtNic = 0
    while vtLast < 0xEF && vtCount < 160 do
        let v = int (vectorAlloc ())
        if lyrVectorReserved v || v < 0x50 || v > 0xEF || v <= vtLast then vtBad <- vtBad + 1
        if v = 0x58 || v = 0x59 || v = 0x5C || v = 0x5D then vtNic <- vtNic + 1
        vtLast <- v
        vtCount <- vtCount + 1
    testInt "A" vtBad
    testInt "B" vtLast
    testInt "C" vtNic
    let mutable vtRes = 0
    let mutable vi = 0x50
    while vi <= 0xEF do
        if lyrVectorReserved vi then vtRes <- vtRes + 1
        vi <- vi + 1
    testInt "D" (vtRes + vtCount)
    testInt "E" (if lyrVectorReserved 0x30 && lyrVectorReserved 0x78 && lyrVectorReserved 0xFF && lyrVectorReserved 0 && not (lyrVectorReserved 0x80) then 1 else 0)

let main () = runLayerTest check
