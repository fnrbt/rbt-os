// Host-only stand-ins for the OS functions os/h264enc.fs calls (prepended by
// enc_host.sh). memCopy: same semantics as os/ipc.fs memCopy.
let memCopy (dst: int) (src: int) (n: int) =
    let n8 = n &&& ~~~7
    let mutable i = 0
    while i < n8 do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8
    while i < n do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1

