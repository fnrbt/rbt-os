# intelUefiMemType on rt.fs bootMemDesc (apply --after the rt set; J then drops gpuBootMap* --after this set).
R = [
("""let intelUefiMemType (phys: int64) =
    let mapBase = gpuBootMapBase
    let mapCount = gpuBootMapCount
    let descSize = gpuBootMapDescSize
    let mutable typ = -1
    let mutable di = 0
    let map = kptrOf (int64 mapBase)
    while di < mapCount && mapBase <> 0 && descSize <> 0 do
        let off = di * descSize
        let b = kRd64 map (off + 8)
        let pages = kRd64 map (off + 24)
        if phys >= b && phys < b + pages * 4096L then typ <- kRd32 map off
        di <- di + 1
    typ
""",
"""let intelUefiMemType (phys: PAddr) =
    let n = bootMemDescCount ()
    let mutable typ = -1
    let mutable di = 0
    while di < n do
        let b = int64 (bootMemDescPhys di)
        if int64 phys >= b && int64 phys < b + bootMemDescPages di * 4096L then typ <- bootMemDescType di
        di <- di + 1
    typ
"""),
("""        let typ = intelUefiMemType intelDsmBase
""", """        let typ = intelUefiMemType (paddrOf intelDsmBase)
"""),
]
