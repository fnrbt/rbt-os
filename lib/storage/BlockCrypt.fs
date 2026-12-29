/// AES-256-XTS encryption as a BlockClient.Device over another Device. The
/// result has the parent's geometry and rights, so such layers can be stacked.
/// Each block is one XTS data unit of 16 bytes to 16 MiB (16 * 2^20), which need
/// not be a multiple of 16.
///
/// Confidentiality only, NOT authentication: modified, swapped, replayed or
/// rolled-back ciphertext decrypts without an error. Equal plaintext written
/// again to the same block gives equal ciphertext. Detect corruption above this
/// layer.
module BlockCrypt

open BlockClient

/// `key` is 64 bytes: two independent 32-byte halves, freshly generated for this
/// volume and never shared with another volume or layer. It is neither modified
/// nor retained; the caller should clear its own copy. The tweak is the block
/// index within `parent`, as a 16-byte little-endian integer.
///
/// The returned function closes this layer and destroys its key schedules. It is
/// idempotent, leaves the parent open, and must be called, as nothing else
/// releases the keys. Later calls return Revoked. A parent call already in
/// progress is not cancelled, but a read that overlaps close yields no plaintext
/// unless its decryption came first.
let create (parent: Device) (key: byte[]) : Result<Device * (unit -> unit), BlockError> =
    let capacity = parent.Capacity
    let blockSize = parent.BlockSize
    let writable = parent.Writable
    if not (parent.IsLive ()) then Error Revoked
    elif capacity <= 0L || not (BlockXts.validBlockSize blockSize) || not (BlockXts.validKey key) then Error InvalidArg
    else
        match BlockXts.create key blockSize with
        | None -> Error IoError
        | Some cipher ->
            let isLive () = BlockXts.isOpen cipher && parent.IsLive ()
            // Same rules and error precedence as BlockGeom: exactly one block.
            let check allowed index (bytes: byte[]) =
                if not (isLive ()) then Error Revoked
                elif not allowed then Error Denied
                elif isNull bytes || bytes.Length <> blockSize then Error InvalidArg
                elif index < 0L || index >= capacity then Error OutOfBounds
                else Ok ()
            let cryptoError () = if BlockXts.isOpen cipher then IoError else Revoked

            // Each operation owns its ciphertext array, and the cipher's lock is
            // never held across a parent call.
            let read index (dst: byte[]) =
                match check true index dst with
                | Error e -> Error e
                | Ok () ->
                    let sealedBytes = Array.zeroCreate<byte> blockSize
                    match parent.Read index sealedBytes with
                    | Error e -> Error e
                    | Ok () ->
                        if BlockXts.transform cipher true index sealedBytes dst then Ok ()
                        else Error (cryptoError ())

            let write index (src: byte[]) =
                match check writable index src with
                | Error e -> Error e
                | Ok () ->
                    let sealedBytes = Array.zeroCreate<byte> blockSize
                    if BlockXts.transform cipher false index src sealedBytes then parent.Write index sealedBytes
                    else Error (cryptoError ())

            let flush () =
                if not (isLive ()) then Error Revoked
                elif not writable then Error Denied
                else parent.Flush ()

            let device: Device =
                { Capacity = capacity; BlockSize = blockSize; Writable = writable
                  IsLive = isLive; Read = read; Write = write; Flush = flush }
            Ok (device, fun () -> BlockXts.close cipher)
