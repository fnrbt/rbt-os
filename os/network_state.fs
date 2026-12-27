module NetworkState

// Per-netsvc-slot cache owned by WifiMgr. A fresh image replaces the slot,
// including when a device is removed or the same slot is reused.
type Link = {
    mutable Wifi: bool
    mutable Mbps: int
    mutable Ip: int
    mutable Gateway: int
    mutable Prefix: int
}

let empty () = { Wifi = false; Mbps = 0; Ip = 0; Gateway = 0; Prefix = 0 }

let update (link: Link) eligible wifi speed configured ip gateway prefix =
    let up = eligible && speed > 0
    let leased = up && configured && ip <> 0
    link.Wifi <- up && wifi
    link.Mbps <- if up then speed else 0
    link.Ip <- if leased then ip else 0
    link.Gateway <- if leased then gateway else 0
    link.Prefix <- if leased then prefix else 0

// The station and netsvc use independent FIFOs. Keep an early lease cached,
// but never advertise it before association or after a station disconnect.
// While DHCP is pending, prefer a working wired route to a bare carrier.
let choose (links: Link[]) associated (offline: Link) =
    let mutable best = offline
    for i = 0 to links.Length - 1 do
        let link = links.[i]
        if link.Mbps > 0 && (not link.Wifi || associated) &&
           (best.Mbps = 0 || (link.Ip <> 0 && best.Ip = 0) ||
            (link.Wifi && not best.Wifi && (link.Ip <> 0 || best.Ip = 0))) then
            best <- link
    best

// Status and ScanEnd are ordered by the station's reply FIFO. Only a status
// from the current command can prove that the matching end was dropped.
let lostSurvey active epoch reportEpoch survey =
    active <> 0 && reportEpoch = epoch && active <> survey
