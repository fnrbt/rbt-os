module AcpiPanel

// ACPI Video Extension, brightness control on a single firmware-owned output.
// Keep only scalars and a private copy of _BCL: _BQC/_BCM may mutate packages.
type Panel =
    private { Node: int
              Method: int
              Table: AcpiBacklight.BacklightTable
              mutable Current: int
              mutable Pending: int }

let level (panel: Panel) = panel.Current

let private query node =
    let result = evalChild node (nsSegOf "_BQC")
    aErr <- 0
    match result with
    | OInt n when n >= 0L && n <= 100L -> int n
    | _ -> -1

let tryBind node onBattery =
    let bcm = childNamed node "_BCM"
    if bcm < 0 || nsType.[bcm] <> tyMethod then None
    else
        let package = evalChild node (nsSegOf "_BCL")
        aErr <- 0
        match package with
        | OPkg entries when entries.Length >= 3 ->
            let raw = Array.zeroCreate entries.Length
            for i = 0 to entries.Length - 1 do
                raw.[i] <-
                    match entries.[i] with
                    | OInt n when n >= 0L && n <= 100L -> int n
                    | _ -> -1
            match AcpiBacklight.parseBcl raw with
            | AcpiBacklight.BlErr _ -> None
            | AcpiBacklight.BlOk table ->
                let actual = query node
                let initial =
                    if actual >= 0 then AcpiBacklight.nearestLevel table actual
                    elif onBattery then table.BatteryDefault
                    else table.AcDefault
                Some { Node = node; Method = bcm; Table = table; Current = initial; Pending = -1 }
        | _ -> None

// Notify is drained inside the interpreter owner's event loop. Do not re-enter
// AML here. Step in _BCL indices so even a sparse table moves on every press.
let notify (panel: Panel) node event =
    if node = panel.Node && (event = 0x86 || event = 0x87) then
        let levels = panel.Table.Levels
        let current = if panel.Pending >= 0 then panel.Pending else panel.Current
        let mutable i = 0
        while i < levels.Length - 1 && levels.[i] < current do i <- i + 1
        let next = if event = 0x86 then min (levels.Length - 1) (i + 1) else max 0 (i - 1)
        panel.Pending <- levels.[next]

let setLevel (panel: Panel) requested =
    let chosen = AcpiBacklight.nearestLevel panel.Table requested
    if chosen = panel.Current then true
    else
        evalNode panel.Method [| OInt (int64 chosen) |] |> ignore
        let ok = aErr = 0
        aErr <- 0
        if ok then
            let actual = query panel.Node
            panel.Current <- if actual < 0 then chosen else AcpiBacklight.nearestLevel panel.Table actual
        ok

let flush (panel: Panel) =
    let target = panel.Pending
    panel.Pending <- -1
    if target < 0 then false else setLevel panel target
