module ScanPolicy

type ScanEntry = {
    Ssid: string
    Rssi: int
    Chan: int
    Sec: int
}

let strongestByName (entries: ResizeArray<ScanEntry>) =
    // Deduplicate by SSID keeping strongest RSSI, then sort strongest first
    let dedup = ResizeArray<ScanEntry>()
    for i = 0 to entries.Count - 1 do
        let e = entries.[i]
        let mutable idx = -1
        for j = 0 to dedup.Count - 1 do
            if dedup.[j].Ssid = e.Ssid then idx <- j
        if idx >= 0 then
            if e.Rssi > dedup.[idx].Rssi then dedup.[idx] <- e
        else
            dedup.Add e
    // Selection sort descending by RSSI
    for i = 0 to dedup.Count - 2 do
        let mutable best = i
        for j = i + 1 to dedup.Count - 1 do
            if dedup.[j].Rssi > dedup.[best].Rssi then best <- j
        if best <> i then
            let tmp = dedup.[i]
            dedup.[i] <- dedup.[best]
            dedup.[best] <- tmp
    dedup
