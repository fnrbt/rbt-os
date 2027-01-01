module DriverLoaderProto

open Wire

// Control-plane contract for the non-special Ring-0 driver-loader service.
// Driver instances, hot-unload, restart, and inventory queries cross this
// typed protocol rather than ambient globals.
[<Protocol>]
type Request =
    | [<WireId(1)>] OpenActor of actorId: int
    | [<WireId(2)>] CloseActor of instanceId: int
    | [<WireId(3)>] UnloadDriver of actorId: int
    | [<WireId(4)>] ReloadDriver of actorId: int
    | [<WireId(5)>] QueryDriver of actorId: int

[<Protocol>]
type Reply =
    | [<WireId(1)>] Opened of instanceId: int * entry: int64 * record: int64 * context: int64
    | [<WireId(2)>] Status of code: int * loadedCount: int * skippedCount: int
    | [<WireId(3)>] DriverInfo of actorId: int * state: int * activeInstances: int * textBytes: int * gotSlots: int
