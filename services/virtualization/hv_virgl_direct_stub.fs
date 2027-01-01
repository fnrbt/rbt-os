module DirectVirgl

// Minimal stub for non-desktop builds (os/files.txt, os/files_system_nt.txt,
// os/files_dinah_cms.txt). No direct VirGL port is ever created in minimal profiles.

type Port = private {
    Unused: int
}

type Session = private {
    UnusedSession: int
}

let create () : Port option = None
let close (_port: Port) : unit = ()
let revoke (_port: Port) : unit = ()
let ready (_port: Port) : bool = false
let acceleratedProfile (_port: Port) : int = -1
let awaitServingOrCancel (_port: Port) (_cancel: RecvEndpoint) : bool = false
let move (_child: ProcIdentity) (_onward: bool) (_port: Port) : Port option = None

let openSession (_port: Port) : Session option = None
let sessionProfile (_s: Session) : int = -1
let retireSession (_s: Session) : unit = ()
let exchange (_port: Port) (_s: Session) (_request: byte[]) : byte[] option = None
let image (_port: Port) (_s: Session) (_lease: uint32) : int = 0
let createVenusSubmitHook () : (HvGpuVenus.VenusSubmitHook * (unit -> unit)) option = None
