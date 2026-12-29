module LinuxCompartments

// Minimal stub for pure-OS builds (os/files.txt). The full compartment,
// portal, and System Linux session implementation lives in
// user/linux/LinuxCompartments.fs (included in os/files_desktop.txt).

let SystemLinuxId = "system-linux"
let DefaultSystemLinuxAccent = 0x2F4858u

type Store = { Dummy: int }
type PortalVfsOps = { Dummy: int }
type PortalSession = { Dummy: int }
type SystemLinuxSession = { LastVerb: string; Heartbeats: int }

let createStore () : Store = { Dummy = 0 }
let seedDefaultCompartments (_store: Store) : unit = ()
let createPortalVfsFromScope (_grant: VfsScope.Grant) : PortalVfsOps = { Dummy = 0 }
let createPortalSession (_vfs: PortalVfsOps) : PortalSession = { Dummy = 0 }
let createSystemLinuxSession (_store: Store) (_compartmentId: string) : SystemLinuxSession =
    { LastVerb = ""; Heartbeats = 0 }

let handlePortalRequest (_sess: PortalSession) (_msgType: uint16) (_kv: (string * string)[]) : bool * string =
    false, "portal disabled in minimal OS build"

let handleSystemLinuxRequest (_sess: SystemLinuxSession) (_msgType: uint16) (_kv: (string * string)[]) : bool * string =
    false, "system-linux disabled in minimal OS build"
