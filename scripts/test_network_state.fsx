#load "../services/network/network_state.fs"

open NetworkState

let check name expected actual =
    if actual <> expected then failwithf "%s: expected %A, got %A" name expected actual

let slots = Array.init 4 (fun _ -> empty ())
let offline = empty ()
let image associated =
    let link = choose slots associated offline
    link.Wifi, link.Mbps, link.Ip, link.Gateway, link.Prefix

let disconnected = false, 0, 0, 0, 0
let wired = false, 1000, 10, 1, 24
let wireless = true, 1200, 20, 2, 16

// A guest static route and a different radio must never be advertised as
// the desktop's uplink. A retained DHCP address is invalid on carrier loss.
update slots.[0] false false 10000 true 99 0 24
update slots.[1] false true 1200 true 30 3 16
update slots.[2] true false 0 true 10 1 24
check "no uplink" disconnected (image true)
update slots.[2] true false 1000 false 10 1 24
check "carrier before lease" (false, 1000, 0, 0, 0) (image false)
update slots.[2] true false 1000 true 10 1 24
check "wired bound" wired (image false)
update slots.[3] true true 1200 false 20 2 16
check "wired during Wi-Fi DHCP" wired (image true)
update slots.[3] true true 1200 true 20 2 16
check "lease before association" wired (image false)
check "association without another net event" wireless (image true)
check "disconnect before carrier event" wired (image false)
update slots.[3] true true 0 true 20 2 16
check "Wi-Fi carrier loss" wired (image true)
update slots.[2] true false 2500 true 10 7 22
check "new gateway/speed with same address" (false, 2500, 10, 7, 22) (image true)
update slots.[2] false false 10000 true 44 0 24
check "slot reused by guest" disconnected (image false)

check "old status cannot cancel a retry" false (lostSurvey 9 9 8 0)
check "survey in flight" false (lostSurvey 9 9 9 9)
check "lost ScanEnd" true (lostSurvey 9 9 9 0)
check "another scan busy" true (lostSurvey 9 9 9 8)
check "late status after ScanEnd" false (lostSurvey 0 9 9 0)
