// Int16, sbyte, byte and uint16 arithmetic wraps at its own width.
open Output

let run ptr =
    let mutable s = 32767s
    let mutable sm = -32768s
    let mutable y = -128y
    let mutable b = 255uy
    let mutable w = 65535us
    store ptr 0 (int64 (s + 1s))
    store ptr 1 (int64 (sm - 1s))
    store ptr 2 (int64 (s * s))
    store ptr 3 (int64 (y - 1y))
    store ptr 4 (int64 (y * y))
    // Observe the sbyte itself, as the original typed printf did. FSI can
    // widen the CLI evaluation stack directly for int64 (-y), yielding 128.
    let negated = [| -y |]
    store ptr 5 (int64 negated.[0])
    store ptr 6 (int64 (b + 1uy))
    store ptr 7 (int64 (b * b))
    store ptr 8 (int64 (0uy - 1uy))
    store ptr 9 (int64 (w + 1us))
    store ptr 10 (int64 (w * w))
    store ptr 11 (int64 (sm / 3s))
    store ptr 12 (int64 (sm % 7s))
    ptr + 13L * 8L
