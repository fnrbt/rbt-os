[<AutoOpen>]
module Ipv6

// IP identities are values, not device grants. Routes are resolved by the
// stack against the currently attached links and pinned for a TCP flow.
[<Struct>]
type StackIp = { V6: bool; Hi: int64; Lo: int64 }

type StackRoute = { Link: int; Source: StackIp; Destination: StackIp; Hop: StackIp; Mtu: int }

let ip4Address ip = { V6 = false; Hi = 0L; Lo = int64 ip }
let ip6Address hi lo = { V6 = true; Hi = hi; Lo = lo }
let private ip6None = ip6Address 0L 0L
let private ip6AllNodes = ip6Address (int64 0xFF02000000000000UL) 1L
let private ip6AllRouters = ip6Address (int64 0xFF02000000000000UL) 2L
let private ip6Solicited target = ip6Address (int64 0xFF02000000000000UL) (0x1FF000000L ||| (target.Lo &&& 0xFFFFFFL))
let private ip6IsLocal addr = (addr.Hi >>> 54) &&& 0x3FFL = 0x3FAL
let private ip6IsMulticast addr = (addr.Hi >>> 56) &&& 0xFFL = 0xFFL
let private ip6GroupMac (addr: StackIp) = 0x333300000000L ||| (addr.Lo &&& 0xFFFFFFFFL)
let private ip6PrefixMatch addr prefix bits =
    if bits = 0 then true
    elif bits <= 64 then (addr.Hi ^^^ prefix.Hi) >>> (64 - bits) = 0L
    else addr.Hi = prefix.Hi && (addr.Lo ^^^ prefix.Lo) >>> (128 - bits) = 0L

let private ip6Read64 p = (int64 (readBE32 p) <<< 32) ||| u32ToI64 (readBE32 (kAdd p 4<bytes>))
let private ip6Write64 p x =
    writeBE32 p (int (x >>> 32))
    writeBE32 (kAdd p 4<bytes>) (int x)

let ip6Read p = ip6Address (ip6Read64 p) (ip6Read64 (kAdd p 8<bytes>))
let private ip6Write p x =
    ip6Write64 p x.Hi
    ip6Write64 (kAdd p 8<bytes>) x.Lo

let ip6Header f src dst proto hops len =
    let ip = kAdd f 14<bytes>
    writeBE32 ip 0x60000000
    writeBE16 (kAdd ip 4<bytes>) len
    kWr8 ip 6<bytes> proto
    kWr8 ip 7<bytes> hops
    ip6Write (kAdd ip 8<bytes>) src
    ip6Write (kAdd ip 24<bytes>) dst

let ip6Checksum f l4 proto len =
    let sum = ndSum16K (kAdd f 22<bytes>) 32<bytes> + proto + len + ndSum16K l4 (len * 1<bytes>)
    (~~~(ndFold sum)) &&& 0xFFFF

type Ip6Prefix = {
    Network: StackIp
    Bits: int
    OnLinkUntil: int64<us>
    AddrUntil: int64<us>
    PreferredUntil: int64<us>
}

type Ip6Router = { Address: StackIp; Until: int64<us> }
type Ip6Neighbor = { Address: StackIp; Mac: int64; Until: int64<us>; Retry: int64<us> }

type Ip6Link = {
    Prefixes: Ip6Prefix[]
    Routers: Ip6Router[]
    Neighbors: Ip6Neighbor[]
    mutable Local: StackIp
    mutable Mac: int64
    mutable Mtu: int
    mutable Solicit: int
    mutable SolicitAt: int64<us>
}

type Ip6Stack = {
    Links: Ip6Link[]
    Tx: int -> int -> int -> int
    Join: int -> int -> unit
    Now: unit -> int64<us>
}

let private emptyPrefix () =
    { Network = ip6None; Bits = -1; OnLinkUntil = 0L<us>; AddrUntil = 0L<us>; PreferredUntil = 0L<us> }

let private emptyRouter () = { Address = ip6None; Until = 0L<us> }
let private emptyNeighbor () = { Address = ip6None; Mac = 0L; Until = 0L<us>; Retry = 0L<us> }

let ip6Create count tx join now =
    { Links = Array.init count (fun _ ->
        { Prefixes = Array.create 8 (emptyPrefix ()); Routers = Array.create 4 (emptyRouter ())
          Neighbors = Array.create 32 (emptyNeighbor ())
          Local = ip6None; Mac = 0L; Mtu = 0; Solicit = 0; SolicitAt = 0L<us> })
      Tx = tx; Join = join; Now = now }

let ip6SetLink (s: Ip6Stack) nd mac mtu =
    let link = s.Links.[nd]
    let prefix = emptyPrefix ()
    let router = emptyRouter ()
    let neighbor = emptyNeighbor ()
    for i = 0 to link.Prefixes.Length - 1 do link.Prefixes.[i] <- prefix
    for i = 0 to link.Routers.Length - 1 do link.Routers.[i] <- router
    for i = 0 to link.Neighbors.Length - 1 do link.Neighbors.[i] <- neighbor
    link.Mtu <- mtu
    link.Mac <- mac
    link.Local <- ip6None
    link.Solicit <- 0
    if mtu >= 1280 then
        let iid = (((mac &&& 0xFFFFFF000000L) <<< 16) ||| 0xFFFE000000L ||| (mac &&& 0xFFFFFFL)) ^^^ 0x0200000000000000L
        link.Local <- ip6Address (int64 0xFE80000000000000UL) iid
        link.Solicit <- 3
        link.SolicitAt <- s.Now ()
        // The I225 MO=0 hash selects destination octet 5 and high nibble of octet 4.
        s.Join nd 0x010
        s.Join nd (int (((iid &&& 0xFFL) <<< 4) ||| ((iid >>> 12) &&& 0xFL)))

let private ip6LinkAddress (link: Ip6Link) (p: Ip6Prefix) = ip6Address p.Network.Hi link.Local.Lo

let ip6Owns (s: Ip6Stack) nd addr =
    let link = s.Links.[nd]
    if link.Mtu < 1280 then false
    elif addr = link.Local then true
    else
        let now = s.Now ()
        let mutable found = false
        let mutable i = 0
        while not found && i < link.Prefixes.Length do
            let p = link.Prefixes.[i]
            found <- p.AddrUntil > now && addr = ip6LinkAddress link p
            i <- i + 1
        found

// Link-local destinations require a zone. Unscoped global routes choose the
// longest live on-link prefix first and a live advertised router second.
let ip6Route (s: Ip6Stack) scope (dst: StackIp) =
    let now = s.Now ()
    let mutable best = -1
    let mutable bestBits = -2
    let mutable source = ip6None
    let mutable hop = ip6None
    if dst <> ip6None && not (ip6IsMulticast dst) && scope >= -1 && scope < s.Links.Length &&
       (scope >= 0 || not (ip6IsLocal dst)) then
        for nd = 0 to s.Links.Length - 1 do
            let link = s.Links.[nd]
            if (scope < 0 || scope = nd) && link.Mtu >= 1280 then
                if ip6IsLocal dst then
                    best <- nd
                    source <- link.Local
                    hop <- dst
                else
                    let mutable onLink = -1
                    let mutable srcRank = -1
                    let mutable src = ip6None
                    for i = 0 to link.Prefixes.Length - 1 do
                        let p = link.Prefixes.[i]
                        let matches = p.Bits >= 0 && ip6PrefixMatch dst p.Network p.Bits
                        if p.OnLinkUntil > now && matches && p.Bits > onLink then onLink <- p.Bits
                        if p.AddrUntil > now then
                            let rank = (if p.PreferredUntil > now then 2 else 0) + (if matches then 1 else 0)
                            if rank > srcRank then
                                srcRank <- rank
                                src <- ip6LinkAddress link p
                    if srcRank >= 0 && onLink >= 0 && onLink > bestBits then
                        best <- nd
                        bestBits <- onLink
                        source <- src
                        hop <- dst
                    elif srcRank >= 0 && bestBits < -1 then
                        let mutable i = 0
                        while bestBits < -1 && i < link.Routers.Length do
                            let r = link.Routers.[i]
                            if r.Until > now then
                                best <- nd
                                bestBits <- -1
                                source <- src
                                hop <- r.Address
                            i <- i + 1
    if best < 0 then None
    else Some { Link = best; Source = source; Destination = dst; Hop = hop; Mtu = 1280 }

// Both a local address and a next hop must remain valid. Independent
// advertisements can cover the same route, so the last matching one wins.
let ip6RouteUntil (s: Ip6Stack) (route: StackRoute) =
    let link = s.Links.[route.Link]
    if link.Mtu < 1280 then deadlineAtUs 0L<us>
    elif ip6IsLocal route.Destination then
        if route.Source = link.Local then deadlineNever else deadlineAtUs 0L<us>
    else
        let mutable address = 0L<us>
        let mutable hop = 0L<us>
        for i = 0 to link.Prefixes.Length - 1 do
            let p = link.Prefixes.[i]
            if p.AddrUntil > address && route.Source = ip6LinkAddress link p then address <- p.AddrUntil
            if route.Hop = route.Destination && p.OnLinkUntil > hop &&
               ip6PrefixMatch route.Destination p.Network p.Bits then hop <- p.OnLinkUntil
        if route.Hop <> route.Destination then
            for i = 0 to link.Routers.Length - 1 do
                let r = link.Routers.[i]
                if r.Address = route.Hop then hop <- max hop r.Until
        deadlineAtUs (min address hop)

let private ip6SendNd (s: Ip6Stack) nd src dst mac kind target flags =
    let isRs = kind = 133
    let len = if isRs then 16 else 32
    let h = ndBufAlloc ()
    if h > 0 then
        let f = ndFrameK h
        let icmp = kAdd f 54<bytes>
        netEthMac f nd mac 0x86DD
        ip6Header f src dst 58 255 len
        kZero icmp (len * 1<bytes>)
        kWr8 icmp 0<bytes> kind
        if not isRs then
            writeBE32 (kAdd icmp 4<bytes>) flags
            ip6Write (kAdd icmp 8<bytes>) target
        let opt = kAdd icmp ((len - 8) * 1<bytes>)
        kWr8 opt 0<bytes> (if kind = 136 then 2 else 1)
        kWr8 opt 1<bytes> 1
        let sourceMac = s.Links.[nd].Mac
        writeBE16 (kAdd opt 2<bytes>) (int (sourceMac >>> 32))
        writeBE32 (kAdd opt 4<bytes>) (int sourceMac)
        writeBE16 (kAdd icmp 2<bytes>) (ip6Checksum f icmp 58 len)
        s.Tx nd h (54 + len) |> ignore

let ip6Advance (s: Ip6Stack) nd =
    let link = s.Links.[nd]
    if link.Solicit > 0 then
        let now = s.Now ()
        if now >= link.SolicitAt then
            ip6SendNd s nd link.Local ip6AllRouters (ip6GroupMac ip6AllRouters) 133 ip6None 0
            link.Solicit <- link.Solicit - 1
            link.SolicitAt <- now + 4000000L<us>
    if link.Solicit > 0 then deadlineAtUs link.SolicitAt else deadlineNever

let private ip6FindNeighbor (link: Ip6Link) dst =
    let mutable i = 0
    while i < link.Neighbors.Length && link.Neighbors.[i].Address <> dst do i <- i + 1
    i

let private ip6NeighborSlot (link: Ip6Link) dst =
    let mutable i = ip6FindNeighbor link dst
    if i = link.Neighbors.Length then
        i <- 0
        for k = 1 to link.Neighbors.Length - 1 do
            if link.Neighbors.[k].Until < link.Neighbors.[i].Until then i <- k
    i

let ip6Resolve (s: Ip6Stack) (route: StackRoute) =
    let nd = route.Link
    let link = s.Links.[nd]
    let i = ip6NeighborSlot link route.Hop
    let entry = link.Neighbors.[i]
    let now = s.Now ()
    if entry.Address = route.Hop && entry.Mac > 0L && entry.Until > now then entry.Mac
    else
        if entry.Address <> route.Hop || entry.Retry <= now then
            link.Neighbors.[i] <- { Address = route.Hop; Mac = 0L; Until = now + 1000000L<us>; Retry = now + 250000L<us> }
            let group = ip6Solicited route.Hop
            let src = if ip6IsLocal route.Hop then link.Local else route.Source
            ip6SendNd s nd src group (ip6GroupMac group) 135 route.Hop 0
        -1L

let ip6ResolveRetry (s: Ip6Stack) (route: StackRoute) =
    let link = s.Links.[route.Link]
    let i = ip6FindNeighbor link route.Hop
    if i < link.Neighbors.Length then deadlineAtUs link.Neighbors.[i].Retry
    else deadlineAtUs (s.Now ())

let private ip6Learn (s: Ip6Stack) nd addr mac =
    let link = s.Links.[nd]
    let i = ip6NeighborSlot link addr
    link.Neighbors.[i] <- { Address = addr; Mac = mac; Until = s.Now () + 30000000L<us>; Retry = 0L<us> }

let private ip6OptionsOk p start len =
    let mutable at = start
    let mutable valid = true
    while valid && at < len do
        if len - at < 2 then valid <- false
        else
            let bytes = kRd8 p ((at + 1) * 1<bytes>) * 8
            valid <- bytes <= len - at && bytes > 0
            at <- at + bytes
    valid

let private ip6OptionMac p len kind =
    let mutable at = 24
    let mutable mac = 0L
    while mac = 0L && at < len do
        let opt = kAdd p (at * 1<bytes>)
        let size = kRd8 opt 1<bytes>
        if kRd8 opt 0<bytes> = kind && size = 1 then mac <- netMacAt (kAdd opt 2<bytes>)
        at <- at + size * 8
    mac

let private ip6OnRa (s: Ip6Stack) nd src mac p len =
    let link = s.Links.[nd]
    let now = s.Now ()
    let maxLifetimeSec = 86400L
    let lifetimeSec = min maxLifetimeSec (int64 (netRd16 (kAdd p 6<bytes>)))
    let lifetime = lifetimeSec * 1000000L<us>
    let mutable router = -1
    let mutable empty = -1
    for i = 0 to link.Routers.Length - 1 do
        if link.Routers.[i].Address = src then router <- i
        elif empty < 0 && link.Routers.[i].Until <= now then empty <- i
    if router < 0 then router <- empty
    if router >= 0 then link.Routers.[router] <- { Address = src; Until = now + lifetime }
    link.Solicit <- 0
    let mutable at = 16
    while at < len do
        let opt = kAdd p (at * 1<bytes>)
        let kind = kRd8 opt 0<bytes>
        let size = kRd8 opt 1<bytes>
        if kind = 1 && size = 1 && netMacAt (kAdd opt 2<bytes>) = mac then ip6Learn s nd src mac
        if kind = 3 && size = 4 then
            let bits = kRd8 opt 2<bytes>
            let flags = kRd8 opt 3<bytes>
            let network = ip6Read (kAdd opt 16<bytes>)
            let valid = min maxLifetimeSec (u32ToI64 (readBE32 (kAdd opt 4<bytes>)))
            let pref = min maxLifetimeSec (u32ToI64 (readBE32 (kAdd opt 8<bytes>)))
            if bits >= 16 && bits <= 128 && not (ip6IsLocal network) && not (ip6IsMulticast network) && pref <= valid then
                let mutable slot = -1
                let mutable free = -1
                for i = 0 to link.Prefixes.Length - 1 do
                    let old = link.Prefixes.[i]
                    if old.Bits = bits && old.Network.V6 && ip6PrefixMatch old.Network network bits then slot <- i
                    elif free < 0 && old.OnLinkUntil <= now && old.AddrUntil <= now then free <- i
                if slot < 0 then slot <- free
                if slot >= 0 then
                    let old = link.Prefixes.[slot]
                    let auto = bits = 64 && flags &&& 0x40 <> 0
                    link.Prefixes.[slot] <-
                        { Network = network; Bits = bits
                          OnLinkUntil = if flags &&& 0x80 <> 0 then now + valid * 1000000L<us> else old.OnLinkUntil
                          AddrUntil = if auto then now + valid * 1000000L<us> else old.AddrUntil
                          PreferredUntil = if auto then now + pref * 1000000L<us> else old.PreferredUntil }
        at <- at + size * 8

// The frame geometry and pseudo-header checksum are verified before dispatch.
let ip6OnNd (s: Ip6Stack) nd f p len src dst =
    if len >= 8 && s.Links.[nd].Mtu >= 1280 && kRd8 f 21<bytes> = 255 && kRd8 p 1<bytes> = 0 then
        let typ = kRd8 p 0<bytes>
        let mac = netMacAt (kAdd f 6<bytes>)
        if mac <> 0L && mac &&& 0x010000000000L = 0L then
            if typ = 134 && len >= 16 && ip6IsLocal src && (dst = ip6AllNodes || ip6Owns s nd dst) && ip6OptionsOk p 16 len then
                ip6OnRa s nd src mac p len
            elif (typ = 135 || typ = 136) && len >= 24 && not (ip6IsMulticast src) && ip6OptionsOk p 24 len then
                let target = ip6Read (kAdd p 8<bytes>)
                if target <> ip6None && not (ip6IsMulticast target) then
                    if typ = 135 && ip6Owns s nd target && (dst = target || dst = ip6Solicited target) then
                        let opt = ip6OptionMac p len 1
                        if src = ip6None then
                            if opt = 0L && dst = ip6Solicited target then
                                ip6SendNd s nd target ip6AllNodes (ip6GroupMac ip6AllNodes) 136 target 0x20000000
                        else
                            if opt = mac then ip6Learn s nd src mac
                            ip6SendNd s nd target src mac 136 target 0x60000000
                    elif typ = 136 && src <> ip6None && ip6Owns s nd dst && kRd8 p 4<bytes> &&& 0x40 <> 0 && ip6OptionMac p len 2 = mac then
                        let link = s.Links.[nd]
                        let i = ip6FindNeighbor link target
                        if i < link.Neighbors.Length && (link.Neighbors.[i].Mac = 0L ||
                           link.Neighbors.[i].Mac = mac || kRd8 p 4<bytes> &&& 0x20 <> 0) then ip6Learn s nd target mac
