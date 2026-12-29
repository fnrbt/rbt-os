/// Per-display leases; the provider separately checks lane and surface kind.
module LeaseClient

let private call instance op arg extra =
    int (CompositImage.invoke instance (CompositWire.request op arg extra))

let allocate instance = call instance LeaseWire.Allocate 0 0
let token instance sid = call instance LeaseWire.Token sid 0
let resolve instance handle = call instance LeaseWire.Token handle 1
let release instance sid = call instance LeaseWire.Release sid 0 |> ignore
