/// Boot trust for native Windows guests: the one CA root the caller read from its
/// scoped fw_cfg object. There is no fallback root and no fallback clock.
module NtTrustBoot

/// Far above any real CA certificate, and bounds the work done on boot input.
let private maxRootBytes = 16384

let private maxInt64 = 9223372036854775807L

/// Unix seconds, or 0 if the time is not representable. NtTrust refuses a clock of 0,
/// both when the grant is created and on every later verification.
let private unixSeconds (bootUs: int64) : int64 =
    let monotonicUs = int64 (nowUs ())
    if monotonicUs < 0L || monotonicUs > maxInt64 - bootUs then 0L
    else (monotonicUs + bootUs) / 1000000L

/// Grant trust in exactly one DER root. wallClock is the UTC time of boot in Unix
/// milliseconds. None if the clock is unset or out of range, or if der is empty,
/// oversized, or anything but a single current, self-signed CA certificate.
let create (wallClock: int64) (der: byte[]) : NtTrust.Grant option =
    if wallClock <= 0L || wallClock > maxInt64 / 1000L then None
    elif der.Length = 0 || der.Length > maxRootBytes then None
    else
        let bootUs = wallClock * 1000L
        NtTrustNative.create (fun () -> unixSeconds bootUs) [| der |]
