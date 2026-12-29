module BlockClient

// Client view of one bounded Block/1 grant. Transfer exactly one block at a
// time. Flush orders prior writes and reports their durable completion.
type BlockError = Revoked | Denied | OutOfBounds | InvalidArg | IoError

type Device = {
    Capacity: int64
    BlockSize: int
    Writable: bool
    IsLive: unit -> bool
    Read: int64 -> byte[] -> Result<unit, BlockError>
    Write: int64 -> byte[] -> Result<unit, BlockError>
    Flush: unit -> Result<unit, BlockError>
}
