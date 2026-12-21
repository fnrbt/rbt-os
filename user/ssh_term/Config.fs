module SshTerm.Config

// Explicit, capability-safe SSH target configuration and host-key pinning.
// Zero ambient ~/.ssh, zero implicit TOFU, zero filesystem access.

type SshHostKeyPin =
    | RejectAll
    | PinnedSha256 of expected: string

type SshAuthSpec =
    | NoAuth
    | PasswordAuth of password: string
    | Ed25519KeyCap of publicKeyBlob: byte[] * privateSeed: byte[]

type SshTargetConfig =
    { User: string
      Host: string
      Port: int
      Cols: int
      Rows: int
      TermType: string
      HostKeyPin: SshHostKeyPin
      Auth: SshAuthSpec
      /// Optional Rbt.Term.Protocol v2 upgrade endpoint hint.
      PreferProtocolV2: bool }

let defaultConfig =
    { User = ""
      Host = ""
      Port = 22
      Cols = 80
      Rows = 24
      TermType = "xterm-256color"
      HostKeyPin = RejectAll
      Auth = NoAuth
      PreferProtocolV2 = false }

let private parsePositiveInt (s: string) : int option =
    if s.Length = 0 then None
    else
        let mutable v = 0
        let mutable ok = true
        for i = 0 to s.Length - 1 do
            let c = s.[i]
            if c >= '0' && c <= '9' && v < 1000000 then
                v <- v * 10 + (int c - int '0')
            else
                ok <- false
        if ok && v > 0 then Some v else None

let private trimAscii (s: string) : string =
    let mutable lo = 0
    let mutable hi = s.Length
    while lo < hi && (s.[lo] = ' ' || s.[lo] = '\t' || s.[lo] = '\r' || s.[lo] = '\n') do
        lo <- lo + 1
    while hi > lo && (s.[hi - 1] = ' ' || s.[hi - 1] = '\t' || s.[hi - 1] = '\r' || s.[hi - 1] = '\n') do
        hi <- hi - 1
    if lo = 0 && hi = s.Length then s else s.Substring(lo, hi - lo)

let private lastIndexOfChar (s: string) (ch: char) : int =
    let mutable found = -1
    let mutable i = s.Length - 1
    while i >= 0 && found < 0 do
        if s.[i] = ch then found <- i
        i <- i - 1
    found

/// Parse explicit target spec: "user@host" or "user@host:port" (e.g. "user@10.0.2.2:2222").
let parseTarget (spec: string) : Result<string * string * int, string> =
    let s = trimAscii spec
    if s.Length = 0 then
        Error "empty ssh target"
    else
        let atIdx = s.IndexOf('@')
        if atIdx <= 0 || atIdx >= s.Length - 1 then
            Error "ssh target must be user@host[:port]"
        else
            let user = s.Substring(0, atIdx)
            let hostPort = s.Substring(atIdx + 1)
            let colonIdx = lastIndexOfChar hostPort ':'
            if colonIdx < 0 then
                Ok (user, hostPort, 22)
            elif colonIdx = 0 || colonIdx = hostPort.Length - 1 then
                Error "invalid host:port in ssh target"
            else
                let host = hostPort.Substring(0, colonIdx)
                match parsePositiveInt (hostPort.Substring(colonIdx + 1)) with
                | Some port when port <= 65535 -> Ok (user, host, port)
                | _ -> Error "port must be 1..65535"

/// Format SHA-256 digest bytes as standard OpenSSH "SHA256:<base64-no-pad>".
let formatFingerprintSha256 (digest: byte[]) : string =
    let alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    let len = digest.Length
    let mutable out = "SHA256:"
    let mutable i = 0
    while i < len do
        let b0 = int digest.[i]
        let b1 = if i + 1 < len then int digest.[i + 1] else 0
        let b2 = if i + 2 < len then int digest.[i + 2] else 0
        let n = (b0 <<< 16) ||| (b1 <<< 8) ||| b2
        out <- out + string alphabet.[(n >>> 18) &&& 63]
        out <- out + string alphabet.[(n >>> 12) &&& 63]
        if i + 1 < len then out <- out + string alphabet.[(n >>> 6) &&& 63]
        if i + 2 < len then out <- out + string alphabet.[n &&& 63]
        i <- i + 3
    out

/// Constant-time host-key pin check (returns false for RejectAll or mismatch).
let verifyHostKeyPin (pin: SshHostKeyPin) (actualDigest: byte[]) : bool =
    match pin with
    | RejectAll -> false
    | PinnedSha256 expected ->
        let actual = formatFingerprintSha256 actualDigest
        if actual.Length <> expected.Length then false
        else
            let mutable diff = 0
            for i = 0 to actual.Length - 1 do
                diff <- diff ||| (int actual.[i] ^^^ int expected.[i])
            diff = 0

/// Encode RFC 4254 SSH_MSG_CHANNEL_REQUEST payload for "pty-req".
let encodePtyReqPayload (recipientChannel: uint32) (termType: string) (cols: int) (rows: int) (pxW: int) (pxH: int) : byte[] =
    let wrU32 (buf: byte[]) off v =
        buf.[off] <- byte ((v >>> 24) &&& 0xFF)
        buf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
        buf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
        buf.[off + 3] <- byte (v &&& 0xFF)
    let reqName = "pty-req"
    // msg(1) + chan(4) + reqLen(4)+req + wantReply(1) + termLen(4)+term + 4*u32 + modesLen(4)+TTY_OP_END(1)
    let total = 1 + 4 + 4 + reqName.Length + 1 + 4 + termType.Length + 16 + 4 + 1
    let buf = Array.zeroCreate<byte> total
    let mutable o = 0
    buf.[o] <- 98uy; o <- o + 1 // SSH_MSG_CHANNEL_REQUEST
    wrU32 buf o (int recipientChannel); o <- o + 4
    wrU32 buf o reqName.Length; o <- o + 4
    for i = 0 to reqName.Length - 1 do buf.[o + i] <- byte reqName.[i]
    o <- o + reqName.Length
    buf.[o] <- 1uy; o <- o + 1 // want_reply = true
    wrU32 buf o termType.Length; o <- o + 4
    for i = 0 to termType.Length - 1 do buf.[o + i] <- byte termType.[i]
    o <- o + termType.Length
    wrU32 buf o cols; o <- o + 4
    wrU32 buf o rows; o <- o + 4
    wrU32 buf o pxW; o <- o + 4
    wrU32 buf o pxH; o <- o + 4
    wrU32 buf o 1; o <- o + 4 // encoded terminal modes length = 1
    buf.[o] <- 0uy            // TTY_OP_END
    buf

/// Encode RFC 4254 SSH_MSG_CHANNEL_REQUEST payload for "shell".
let encodeShellReqPayload (recipientChannel: uint32) : byte[] =
    let wrU32 (buf: byte[]) off v =
        buf.[off] <- byte ((v >>> 24) &&& 0xFF)
        buf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
        buf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
        buf.[off + 3] <- byte (v &&& 0xFF)
    let reqName = "shell"
    let total = 1 + 4 + 4 + reqName.Length + 1
    let buf = Array.zeroCreate<byte> total
    buf.[0] <- 98uy
    wrU32 buf 1 (int recipientChannel)
    wrU32 buf 5 reqName.Length
    for i = 0 to reqName.Length - 1 do buf.[9 + i] <- byte reqName.[i]
    buf.[9 + reqName.Length] <- 1uy // want_reply = true
    buf

/// Encode RFC 4254 SSH_MSG_CHANNEL_REQUEST payload for "window-change".
let encodeWindowChangePayload (recipientChannel: uint32) (cols: int) (rows: int) (pxW: int) (pxH: int) : byte[] =
    let wrU32 (buf: byte[]) off v =
        buf.[off] <- byte ((v >>> 24) &&& 0xFF)
        buf.[off + 1] <- byte ((v >>> 16) &&& 0xFF)
        buf.[off + 2] <- byte ((v >>> 8) &&& 0xFF)
        buf.[off + 3] <- byte (v &&& 0xFF)
    let reqName = "window-change"
    let total = 1 + 4 + 4 + reqName.Length + 1 + 16
    let buf = Array.zeroCreate<byte> total
    let mutable o = 0
    buf.[o] <- 98uy; o <- o + 1
    wrU32 buf o (int recipientChannel); o <- o + 4
    wrU32 buf o reqName.Length; o <- o + 4
    for i = 0 to reqName.Length - 1 do buf.[o + i] <- byte reqName.[i]
    o <- o + reqName.Length
    buf.[o] <- 0uy; o <- o + 1 // want_reply = false
    wrU32 buf o cols; o <- o + 4
    wrU32 buf o rows; o <- o + 4
    wrU32 buf o pxW; o <- o + 4
    wrU32 buf o pxH
    buf

let formatTarget (cfg: SshTargetConfig) : string =
    if cfg.Host.Length = 0 then "(unconfigured)"
    else cfg.User + "@" + cfg.Host + ":" + string cfg.Port
