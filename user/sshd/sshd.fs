module Sshd

// ============================================================================
// Ring-0 SSH-2 server powered by /home/dave/Dev/rbt-ssh (compiled under #if RBT)
// serving an interactive & exec Root Dinah REPL on TCP port 22.
//
// Self-contained module: wire into os/files_desktop.txt and os/kernel.fs
// without modifying any other OS subsystem.
//
// Boot configuration via fw_cfg (sampled before AP / scheduler startup):
//   opt/rbt-os/sshd-pass   Password for user "root" (default "rbt-os")
//   opt/rbt-os/sshd-key    Authorized OpenSSH ssh-ed25519 public key line
// ============================================================================

open Rbt.Ssh

type Config = {
    Port: int
    Username: string
    Password: string
    AuthorizedKeyLine: string
}

let defaultConfig : Config = {
    Port = 22
    Username = "root"
    Password = "rbt-os"
    AuthorizedKeyLine = ""
}

// ============================================================================
// Pure-F# string / formatting helpers (rbtc-safe)
// ============================================================================

let private isSpace (c: char) = c = ' ' || c = '\t' || c = '\r' || c = '\n'

let private trim (s: string) : string =
    let mutable a = 0
    while a < s.Length && isSpace s.[a] do a <- a + 1
    let mutable b = s.Length
    while b > a && isSpace s.[b - 1] do b <- b - 1
    if a = 0 && b = s.Length then s else s.Substring(a, b - a)

let private intToDec (v: int) : string =
    if v = 0 then "0"
    elif v = -2147483648 then "-2147483648"
    else
        let neg = v < 0
        let mutable n = if neg then -v else v
        let mutable out = ""
        while n > 0 do
            let d = n % 10
            out <- string (char (48 + d)) + out
            n <- n / 10
        if neg then "-" + out else out

let private i64ToDec (v: int64) : string =
    if v = 0L then "0"
    elif v = -9223372036854775808L then "-9223372036854775808"
    else
        let neg = v < 0L
        let mutable n = if neg then -v else v
        let mutable out = ""
        while n > 0L do
            let d = int (n % 10L)
            out <- string (char (48 + d)) + out
            n <- n / 10L
        if neg then "-" + out else out

let private hexDigit (n: int) : char =
    let d = n &&& 0xF
    if d < 10 then char (48 + d) else char (87 + d)

let private hexN (v: int) (digits: int) : string =
    let mutable out = ""
    let mutable i = digits - 1
    while i >= 0 do
        out <- out + string (hexDigit (v >>> (i * 4)))
        i <- i - 1
    out

let private ipToStr (ip: uint32) : string =
    intToDec (int ((ip >>> 24) &&& 0xFFu))
    + "." + intToDec (int ((ip >>> 16) &&& 0xFFu))
    + "." + intToDec (int ((ip >>> 8) &&& 0xFFu))
    + "." + intToDec (int (ip &&& 0xFFu))

let private parseIpv4 (s: string) : int option =
    let t = trim s
    let mutable octets = Array.zeroCreate<int> 4
    let mutable idx = 0
    let mutable cur = 0
    let mutable digits = 0
    let mutable ok = true
    let mutable i = 0
    while ok && i < t.Length do
        let c = t.[i]
        if c >= '0' && c <= '9' then
            cur <- cur * 10 + (int c - 48)
            digits <- digits + 1
            if cur > 255 || digits > 3 then ok <- false
        elif c = '.' then
            if digits = 0 || idx >= 3 then ok <- false
            else
                octets.[idx] <- cur
                idx <- idx + 1
                cur <- 0
                digits <- 0
        else ok <- false
        i <- i + 1
    if ok && idx = 3 && digits > 0 then
        octets.[3] <- cur
        Some ((octets.[0] <<< 24) ||| (octets.[1] <<< 16) ||| (octets.[2] <<< 8) ||| octets.[3])
    else None

let private bytesToAscii (src: byte[]) (off: int) (len: int) : string =
    if len <= 0 then ""
    else
        let h = bufAllocPrivate (len * 1<bytes>)
        if h = 0 then ""
        else
            let p = bufAtPtr h 0 len
            for i = 0 to len - 1 do kWr8 p (i * 1<bytes>) (int src.[off + i])
            let s = strFromBytes p (len * 1<bytes>)
            bufRelease h
            s

let private readFwString (name: string) (maxLen: int) : string =
    let key = fwcfgFind name
    if key = 0 then ""
    else
        fwcfgSel key
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let mutable n = 0
            let mutable done_ = false
            while not done_ && n < maxLen do
                let b = fwcfgByte ()
                if b = 0 then done_ <- true
                else
                    kWr8 tmp (n * 1<bytes>) b
                    n <- n + 1
            let s = if n > 0 then trim (strFromBytes tmp (n * 1<bytes>)) else ""
            pageFreeK tmp
            s

/// Read SSHD configuration from fw_cfg before scheduler/AP startup.
let readBootConfig () : Config =
    let pw = readFwString "opt/rbt-os/sshd-pass" 127
    let keyLine = readFwString "opt/rbt-os/sshd-key" 511
    {
        Port = 22
        Username = "root"
        Password = if pw.Length > 0 then pw else "rbt-os"
        AuthorizedKeyLine = keyLine
    }

// ============================================================================
// rbt-crypto backend wired to lib/crypto/crypto.fs native x86-64 intrinsics
// ============================================================================

let private align16 (n: int) = (n + 15) &&& ~~~15

let private withCryptoBuf (size: int) (f: KPtr -> 'T) : 'T =
    let h = cryptoCtxNew (if size < 64 then 64 else size)
    if bufRaw h = 0 then failwith "sshd: out of crypto buffer memory"
    try
        f (bufAddrK h)
    finally
        cryptoCtxFree h

let private copyIn (dst: KPtr) (off: int) (src: byte[]) (srcOff: int) (len: int) =
    for i = 0 to len - 1 do
        kWr8 dst ((off + i) * 1<bytes>) (int src.[srcOff + i])

let private copyOut (src: KPtr) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) =
    for i = 0 to len - 1 do
        dst.[dstOff + i] <- byte (kRd8 src ((srcOff + i) * 1<bytes>))

let private hashOutLen (alg: int) : int =
    if alg = CRYPTO_SHA1 then 20
    elif alg = CRYPTO_SHA224 then 28
    elif alg = CRYPTO_SHA256 then 32
    elif alg = CRYPTO_SHA384 then 48
    elif alg = CRYPTO_SHA512 then 64
    else failwith "sshd: unsupported hash algorithm"

let private isAllZeroBytes (b: byte[]) : bool =
    let mutable acc = 0
    for i = 0 to b.Length - 1 do acc <- acc ||| int b.[i]
    acc = 0

let private installCryptoBackend () =
    let backend : RbtCryptoBackend = {
        RandomBytes = fun n ->
            if n <= 0 then [||]
            else
                withCryptoBuf n (fun b ->
                    if cryptoRandom b n <> 1 then failwith "sshd: CSPRNG unavailable"
                    let out = Array.zeroCreate<byte> n
                    copyOut b 0 out 0 n
                    out)

        Hash = fun alg data ->
            let feat = cryptoFeatures ()
            let outLen = hashOutLen alg
            let outOff = align16 (if data.Length > 0 then data.Length else 1)
            withCryptoBuf (outOff + outLen) (fun b ->
                if data.Length > 0 then copyIn b 0 data 0 data.Length
                let got = cryptoHash alg (kRaw (kAdd b (outOff * 1<bytes>))) (kRaw b) data.Length feat
                if got <> outLen then failwith "sshd: hash failed"
                let out = Array.zeroCreate<byte> outLen
                copyOut b outOff out 0 outLen
                out)

        HmacSha256 = fun key data ->
            let feat = cryptoFeatures ()
            let keyLen = key.Length
            let dataLen = data.Length
            let dataOff = align16 (if keyLen > 0 then keyLen else 1)
            let outOff = dataOff + align16 (if dataLen > 0 then dataLen else 1)
            withCryptoBuf (outOff + 32) (fun b ->
                if keyLen > 0 then copyIn b 0 key 0 keyLen
                if dataLen > 0 then copyIn b dataOff data 0 dataLen
                let got =
                    cryptoHmac CRYPTO_SHA256
                        (kRaw (kAdd b (outOff * 1<bytes>)))
                        (kRaw b) keyLen
                        (kRaw (kAdd b (dataOff * 1<bytes>))) dataLen
                        feat
                if got <> 32 then failwith "sshd: hmac-sha256 failed"
                let out = Array.zeroCreate<byte> 32
                copyOut b outOff out 0 32
                out)

        FixedTimeEquals = fun a b ->
            if a.Length <> b.Length then false
            elif a.Length = 0 then true
            else
                let len = a.Length
                let bOff = align16 len
                withCryptoBuf (bOff + len) (fun ptr ->
                    copyIn ptr 0 a 0 len
                    copyIn ptr bOff b 0 len
                    cryptoCtEq (kRaw ptr) (kRaw (kAdd ptr (bOff * 1<bytes>))) len = 1)

        Aes256Ctr = fun key iv data ->
            if key.Length <> 32 || iv.Length <> 16 then failwith "sshd: invalid AES-256-CTR key/iv"
            if data.Length = 0 then [||]
            else
                let feat = cryptoFeatures ()
                let ctxOff = 0
                let keyOff = align16 CRYPTO_AES_CTX
                let ctrOff = keyOff + 32
                let inOff = ctrOff + 16
                let outOff = inOff + align16 data.Length
                withCryptoBuf (outOff + data.Length) (fun b ->
                    copyIn b keyOff key 0 32
                    copyIn b ctrOff iv 0 16
                    copyIn b inOff data 0 data.Length
                    let rounds = cryptoAesInit (kRaw (kAdd b (ctxOff * 1<bytes>))) (kRaw (kAdd b (keyOff * 1<bytes>))) 32 feat
                    if rounds <> 14 then failwith "sshd: aes256 init failed"
                    cryptoAesCtr
                        (kRaw (kAdd b (ctxOff * 1<bytes>)))
                        (kRaw (kAdd b (ctrOff * 1<bytes>)))
                        (kRaw (kAdd b (inOff * 1<bytes>)))
                        (kRaw (kAdd b (outOff * 1<bytes>)))
                        data.Length
                        feat |> ignore
                    let out = Array.zeroCreate<byte> data.Length
                    copyOut b outOff out 0 data.Length
                    out)

        X25519Base = fun scalar ->
            if scalar.Length <> 32 then None
            else
                withCryptoBuf 64 (fun b ->
                    copyIn b 0 scalar 0 32
                    if cryptoX25519Base (kRaw (kAdd b 32<bytes>)) (kRaw b) <> 1 then None
                    else
                        let out = Array.zeroCreate<byte> 32
                        copyOut b 32 out 0 32
                        Some out)

        X25519 = fun scalar peerPub ->
            if scalar.Length <> 32 || peerPub.Length <> 32 then None
            else
                withCryptoBuf 96 (fun b ->
                    copyIn b 0 scalar 0 32
                    copyIn b 32 peerPub 0 32
                    if cryptoX25519 (kRaw (kAdd b 64<bytes>)) (kRaw b) (kRaw (kAdd b 32<bytes>)) <> 1 then None
                    else
                        let out = Array.zeroCreate<byte> 32
                        copyOut b 64 out 0 32
                        if isAllZeroBytes out then None else Some out)

        Ed25519PublicKey = fun privKey ->
            if privKey.Length <> 32 then None
            else
                let feat = cryptoFeatures ()
                withCryptoBuf 64 (fun b ->
                    copyIn b 0 privKey 0 32
                    if cryptoEd25519Pubkey (kRaw (kAdd b 32<bytes>)) (kRaw b) feat <> 1 then None
                    else
                        let out = Array.zeroCreate<byte> 32
                        copyOut b 32 out 0 32
                        Some out)

        Ed25519Sign = fun privKey msg ->
            if privKey.Length <> 32 then None
            else
                let feat = cryptoFeatures ()
                let msgOff = 32
                let sigOff = msgOff + align16 (if msg.Length > 0 then msg.Length else 1)
                withCryptoBuf (sigOff + 64) (fun b ->
                    copyIn b 0 privKey 0 32
                    if msg.Length > 0 then copyIn b msgOff msg 0 msg.Length
                    if cryptoEd25519Sign (kRaw (kAdd b (sigOff * 1<bytes>))) (kRaw b) (kRaw (kAdd b (msgOff * 1<bytes>))) msg.Length feat <> 1 then
                        None
                    else
                        let out = Array.zeroCreate<byte> 64
                        copyOut b sigOff out 0 64
                        Some out)

        Ed25519Verify = fun pubKey msg sigBytes ->
            if pubKey.Length <> 32 || sigBytes.Length <> 64 then false
            else
                let feat = cryptoFeatures ()
                let pubOff = 64
                let msgOff = 96
                withCryptoBuf (msgOff + (if msg.Length > 0 then msg.Length else 1)) (fun b ->
                    copyIn b 0 sigBytes 0 64
                    copyIn b pubOff pubKey 0 32
                    if msg.Length > 0 then copyIn b msgOff msg 0 msg.Length
                    cryptoEd25519Verify (kRaw b) (kRaw (kAdd b (pubOff * 1<bytes>))) (kRaw (kAdd b (msgOff * 1<bytes>))) msg.Length feat = 1)

        RsaPkcs1Verify = fun sigBytes modulus expInt digest hashAlg ->
            if hashAlg < 1 || hashAlg > 5
               || modulus.Length < 256 || modulus.Length > 512
               || sigBytes.Length <> modulus.Length
               || expInt < 3 || expInt % 2 = 0 then false
            else
                let modOff = align16 sigBytes.Length
                let hashOff = modOff + align16 modulus.Length
                withCryptoBuf (hashOff + digest.Length) (fun b ->
                    copyIn b 0 sigBytes 0 sigBytes.Length
                    copyIn b modOff modulus 0 modulus.Length
                    copyIn b hashOff digest 0 digest.Length
                    cryptoRsaPkcs1Verify
                        (kRaw b) sigBytes.Length
                        (kRaw (kAdd b (modOff * 1<bytes>))) modulus.Length
                        expInt
                        (kRaw (kAdd b (hashOff * 1<bytes>))) hashAlg = 1)
    }
    Crypto.installRbtBackend backend

// ============================================================================
// Ring-0 TCP listener / stream client over NetEndpoint (services/network/net.fs, services/network/tcp.fs)
// ============================================================================

type private TcpSock = {
    mutable SockId: int64
    mutable Eof: bool
    mutable Closed: bool
    mutable RxOff: int
    mutable InFlight: int
    RxChunks: ResizeArray<byte[]>
}

type private NetConnMgr = {
    Ep: NetEndpoint
    Socks: TcpSock[]
    AcceptQueue: ResizeArray<struct (int64 * uint32 * int)>
    mutable OpenAck: bool
    mutable Disconnected: bool
    mutable ListenReady: bool
    mutable ListenSock: int64
    mutable ListenStatus: int64
    mutable PingReady: bool
    mutable PingStatus: int64
    mutable PingRttUs: int64
    mutable PingIp: uint32
    mutable StatusReady: bool
    mutable StatusNd: int
    mutable StatusBdf: int
    mutable StatusIp: uint32
    mutable StatusPrefix: int
    mutable StatusGw: uint32
    mutable StatusMbps: int
    mutable StatusCfg: int
    mutable StatusDevs: int
}

let private findSock (nm: NetConnMgr) (sockId: int64) : TcpSock option =
    let mutable found : TcpSock option = None
    let mutable i = 0
    while i < nm.Socks.Length && found.IsNone do
        if nm.Socks.[i].SockId = sockId then found <- Some nm.Socks.[i]
        i <- i + 1
    found

let private allocSock (nm: NetConnMgr) (sockId: int64) : TcpSock option =
    match findSock nm sockId with
    | Some s ->
        s.Eof <- false
        s.Closed <- false
        s.RxOff <- 0
        s.InFlight <- 0
        s.RxChunks.Clear()
        Some s
    | None ->
        let mutable found : TcpSock option = None
        let mutable i = 0
        while i < nm.Socks.Length && found.IsNone do
            if nm.Socks.[i].SockId < 0L then
                let s = nm.Socks.[i]
                s.SockId <- sockId
                s.Eof <- false
                s.Closed <- false
                s.RxOff <- 0
                s.InFlight <- 0
                s.RxChunks.Clear()
                found <- Some s
            i <- i + 1
        found

let private handleNetMsg (nm: NetConnMgr) (h: int) =
    let m = netMsgOf h
    let op = int m.op
    if op = nmOpen then
        nm.OpenAck <- true
    elif op = nmTcpListen then
        nm.ListenSock <- m.sock
        nm.ListenStatus <- m.status
        nm.ListenReady <- true
    elif op = nmTcpAccept then
        if m.status = 0L && m.arg >= 0L then
            allocSock nm m.arg |> ignore
            nm.AcceptQueue.Add (struct (m.arg, uint32 m.ip, int (m.port &&& 0xFFFFL)))
    elif op = nmTcpData then
        let len = int m.len
        if len > 0 && len <= netMaxData then
            match findSock nm m.sock with
            | Some s ->
                let chunk = Array.zeroCreate<byte> len
                let src = netData h
                for k = 0 to len - 1 do chunk.[k] <- byte (kRd8 src (k * 1<bytes>))
                s.RxChunks.Add chunk
            | None -> ()
    elif op = nmTcpSent then
        match findSock nm m.sock with
        | Some s -> s.InFlight <- s.InFlight - int m.arg
        | None -> ()
    elif op = nmTcpEof then
        match findSock nm m.sock with
        | Some s -> s.Eof <- true
        | None -> ()
    elif op = nmTcpClosed then
        match findSock nm m.sock with
        | Some s ->
            s.Closed <- true
            s.Eof <- true
        | None -> ()
    elif op = nmPing then
        nm.PingIp <- uint32 m.ip
        nm.PingRttUs <- m.arg2
        nm.PingStatus <- m.status
        nm.PingReady <- true
    elif op = nmStatus then
        nm.StatusNd <- int m.nd
        nm.StatusBdf <- int m.sock
        nm.StatusIp <- uint32 m.ip
        nm.StatusPrefix <- int m.port
        nm.StatusGw <- uint32 m.arg
        nm.StatusMbps <- int m.arg3
        nm.StatusCfg <- int m.status
        nm.StatusDevs <- int m.len
        nm.StatusReady <- true
    bufRelease h

let private drainNet (nm: NetConnMgr) =
    let mutable budget = 64
    while budget > 0 do
        let h = netTryRecv nm.Ep
        if h <= 0 then budget <- 0
        else
            handleNetMsg nm h
            budget <- budget - 1

let private waitNet (nm: NetConnMgr) deadline =
    let h = syncUntil (netRecvEvent nm.Ep) deadline
    if h = ENDPOINT_CLOSED then nm.Disconnected <- true
    elif h > 0 && netTake nm.Ep h = 1 then handleNetMsg nm h

let private makeTransport (nm: NetConnMgr) (sockId: int64) : RbtSshTransport =
    let mutable closed = false
    {
        Read = fun buf off count ->
            if closed || count <= 0 then 0
            else
                let mutable result = -999
                while result = -999 && not nm.Disconnected do
                    drainNet nm
                    match findSock nm sockId with
                    | None -> result <- 0
                    | Some s ->
                        if s.RxChunks.Count > 0 then
                            let mutable copied = 0
                            while copied < count && s.RxChunks.Count > 0 do
                                let ch = s.RxChunks.[0]
                                let avail = ch.Length - s.RxOff
                                let take = if avail < count - copied then avail else count - copied
                                for i = 0 to take - 1 do
                                    buf.[off + copied + i] <- ch.[s.RxOff + i]
                                copied <- copied + take
                                s.RxOff <- s.RxOff + take
                                if s.RxOff >= ch.Length then
                                    s.RxChunks.RemoveAt 0
                                    s.RxOff <- 0
                            result <- copied
                        elif s.Eof || s.Closed then
                            result <- 0
                        else
                            waitNet nm deadlineNever
                if result = -999 then 0 else result

        Write = fun buf off count ->
            if closed || count < 0 then -1
            elif count = 0 then 0
            else
                let mutable sent = 0
                let mutable failed = false
                while not failed && not nm.Disconnected && sent < count do
                    drainNet nm
                    match findSock nm sockId with
                    | None -> failed <- true
                    | Some s when s.Closed -> failed <- true
                    | Some s when s.InFlight >= tcQMax -> waitNet nm deadlineNever
                    | Some s ->
                        let chunk = if count - sent < netMaxData then count - sent else netMaxData
                        let generation = bufGeneration ()
                        let h = netMsgAlloc nmTcpSend
                        if h <= 0 then
                            let wake = Choose(netRecvEvent nm.Ep, Wrap(BuffersChanged generation, fun _ -> 0))
                            let word = syncUntil wake deadlineNever
                            if word = ENDPOINT_CLOSED then nm.Disconnected <- true
                            elif word > 0 && netTake nm.Ep word = 1 then handleNetMsg nm word
                        else
                            let mutable m = netMsgOf h
                            m.sock <- sockId
                            m.len <- int64 chunk
                            let dst = netData h
                            for k = 0 to chunk - 1 do
                                kWr8 dst (k * 1<bytes>) (int buf.[off + sent + k])
                            if netSendUntil nm.Ep h deadlineNever = 1 then
                                s.InFlight <- s.InFlight + 1
                                sent <- sent + chunk
                            else
                                bufRelease h
                                failed <- true
                if failed || nm.Disconnected then -1 else sent

        Close = fun () ->
            if not closed then
                closed <- true
                let h = netMsgAlloc nmTcpClose
                if h > 0 then
                    let mutable m = netMsgOf h
                    m.sock <- sockId
                    if netSendUntil nm.Ep h (deadlineInMs 3000L<ms>) <> 1 then bufRelease h
                match findSock nm sockId with
                | Some s ->
                    s.SockId <- -1L
                    s.Eof <- true
                    s.Closed <- true
                    s.RxOff <- 0
                    s.RxChunks.Clear()
                | None -> ()
    }

let private queryNetInfo (nm: NetConnMgr) : string =
    let mutable out = ""
    let mutable nd = 0
    let mutable devCount = 4
    while nd < devCount && nd < ndMax do
        nm.StatusReady <- false
        let h = netMsgAlloc nmStatus
        if h > 0 then
            let mutable m = netMsgOf h
            m.nd <- int64 nd
            if netSend nm.Ep h = 1 then
                let lim = deadlineInMs 200L<ms>
                while not nm.StatusReady && not nm.Disconnected && not (deadlinePassed lim) do
                    waitNet nm lim
                if nm.StatusReady then
                    if nm.StatusDevs > 0 && nm.StatusDevs < ndMax then devCount <- nm.StatusDevs
                    if nm.StatusCfg >= 0 then
                        out <-
                            out + "nd" + intToDec nd
                            + " bdf=0x" + hexN nm.StatusBdf 4
                            + " ip=" + ipToStr nm.StatusIp + "/" + intToDec nm.StatusPrefix
                            + " gw=" + ipToStr nm.StatusGw
                            + " link=" + (if nm.StatusMbps > 0 then intToDec nm.StatusMbps + "Mbps" else "down")
                            + " cfg=" + intToDec nm.StatusCfg + "\n"
            else
                bufRelease h
        nd <- nd + 1
    if out.Length = 0 then "no network interfaces configured\n" else out

let private runNetPing (nm: NetConnMgr) (ipStr: string) : string =
    match parseIpv4 ipStr with
    | None -> "error: invalid IPv4 address: " + ipStr + "\n"
    | Some ip ->
        nm.PingReady <- false
        let h = netMsgAlloc nmPing
        if h <= 0 then "error: out of net buffers\n"
        else
            let mutable m = netMsgOf h
            m.ip <- int64 ip
            m.arg <- 1L
            if netSend nm.Ep h <> 1 then
                bufRelease h
                "error: net request ring full\n"
            else
                let lim = deadlineInMs 1500L<ms>
                while not nm.PingReady && not nm.Disconnected && not (deadlinePassed lim) do
                    waitNet nm lim
                if not nm.PingReady then "ping " + ipStr + ": timeout\n"
                elif nm.PingStatus = 0L then
                    "ping " + ipToStr nm.PingIp + ": ok rtt=" + i64ToDec nm.PingRttUs + "us\n"
                else
                    "ping " + ipStr + ": unreachable (status=" + i64ToDec nm.PingStatus + ")\n"

// ============================================================================
// Root system / disk / FAT32 / Wi-Fi inspection helpers
// ============================================================================

let private totalUsableRamMiB () : int64 =
    let n = bootMemDescCount ()
    let mutable pages = 0L
    for i = 0 to n - 1 do
        let t = bootMemDescType i
        if t = 7 || t = 1 || t = 2 || t = 3 || t = 4 then
            pages <- pages + bootMemDescPages i
    (pages * 4096L) / 1048576L

let private procStateName (st: int64) : string =
    if st = rtProcReady then "READY"
    elif st = rtProcRunning then "RUN"
    elif st = rtProcDead then "DEAD"
    elif st = rtProcReserved then "RESV"
    elif st = rtProcExiting then "EXIT"
    elif st = rtProcYielding then "YIELD"
    else "FREE"

let private sysProcsText () : string =
    let mutable out = "PID  STATE  CPU  NAME\n"
    for pid = 1 to maxProcs - 1 do
        let r = rtProcRec pid
        let st = Raw.rd64 r
        if st <> rtProcFree then
            let cpu = int (Raw.rd64 (r + 72L))
            let mutable name = ""
            let mutable i = 0
            while i < 15 do
                let c = rtProcNameAt pid i
                if c = 0 then i <- 15
                else
                    name <- name + string (char c)
                    i <- i + 1
            out <- out + intToDec pid + "    " + procStateName st + "   " + intToDec cpu + "    " + name + "\n"
    out

let private sysPciText () : string =
    let n = pciCount ()
    let mutable out = ""
    for i = 0 to n - 1 do
        let b = pciBusOf i
        let d = pciDevOf i
        let f = pciFnOf i
        let ven = pciVendorOf i
        let dev = pciDeviceOf i
        let cls = pciClassOf i
        out <- out + hexN b 2 + ":" + hexN d 2 + "." + hexN f 1
            + " " + hexN ven 4 + ":" + hexN dev 4
            + " class=" + hexN cls 6 + "\n"
    if out.Length = 0 then "no PCI devices\n" else out

let private logSnapshot (query: DinahLogs.Query) : string =
    let logs = DinahLogs.readOnly
    let cursor = logs.Start query
    let mutable complete = logs.Step cursor
    while not complete do complete <- logs.Step cursor
    DinahLogs.takeText cursor

let private bdevKindLabel (k: int) : string =
    if k = BDEV_NVME then "NVMe"
    elif k = BDEV_AHCI then "AHCI"
    elif k = BDEV_VIRTIO then "VirtIO"
    elif k = BDEV_SCSI then "SCSI"
    elif k = BDEV_USB then "USB"
    elif k = BDEV_SDHCI then "SDHCI"
    else "other"

let private disksListText () : string =
    if bdevCount <= 0 then "no block devices\n"
    else
        let mutable out = "DEV  KIND    BLOCKS       BLKSIZE  SIZE_MIB  FLAGS\n"
        for d = 0 to bdevCount - 1 do
            let k = bdevKind d
            let bs = bdevBlockSize d
            let blks = bdevNumBlocks64 d
            let mib = (blks * int64 bs) / 1048576L
            let fl = bdevFlags d
            let ro = if (fl &&& BDEV_READ_ONLY) <> 0 then "RO" else "RW"
            out <- out + intToDec d + "    " + bdevKindLabel k
                + "   " + i64ToDec blks + "  " + intToDec bs
                + "      " + i64ToDec mib + "      " + ro + "\n"
        out

let private disksPartitionsText (filterDev: int) : string =
    if partCount <= 0 then "no partitions\n"
    else
        let mutable out = "PART  DEV  START        BLOCKS       KIND          WR  NAME\n"
        let mutable shown = 0
        for i = 0 to partCount - 1 do
            let dev = partDev i
            if filterDev < 0 || dev = filterDev then
                let start = partStart64 i
                let len = partLen64 i
                let kind = partKindName (partKind i)
                let wr = if partWritable i <> 0 then "RW" else "RO"
                let mutable name = ""
                if not (kIsNull partNames) then
                    let np = kAdd partNames (i * 64<bytes>)
                    let mutable j = 0
                    while j < 63 do
                        let c = kRd8 np (j * 1<bytes>)
                        if c = 0 then j <- 63
                        else
                            name <- name + string (char c)
                            j <- j + 1
                out <- out + intToDec i + "     " + intToDec dev
                    + "    " + i64ToDec start + "  " + i64ToDec len
                    + "  " + kind + "  " + wr + "  " + name + "\n"
                shown <- shown + 1
        if shown = 0 then "no partitions on device " + intToDec filterDev + "\n" else out

let private wifiStatusText () : string =
    let n = pciCount ()
    let mutable out = ""
    for i = 0 to n - 1 do
        let cls = pciClassOf i
        if (cls >>> 8) = 0x0280 then
            let ven = pciVendorOf i
            let dev = pciDeviceOf i
            let chip =
                if ven = 0x8086 then "Intel Wi-Fi"
                elif ven = 0x14C3 then "MediaTek Wi-Fi"
                elif ven = 0x10EC then "Realtek Wi-Fi"
                else "Wireless"
            out <- out + chip + " "
                + hexN (pciBusOf i) 2 + ":" + hexN (pciDevOf i) 2 + "." + hexN (pciFnOf i) 1
                + " (" + hexN ven 4 + ":" + hexN dev 4 + ")\n"
    if out.Length = 0 then "no Wi-Fi PCI devices detected\n"
    else out + "note: station/link state is isolated in the wlan actor proc\n"

// --- Minimal read-only FAT32 helper for fs.ls / fs.cat ---

type private Fat32Vol = {
    Handle: int
    DmaBuf: int
    DmaPtr: KPtr
    FatStart: int
    DataStart: int
    Spc: int
    RootClus: int
}

let private rdU16LE (p: KPtr) (off: int) = kRd8 p (off * 1<bytes>) ||| (kRd8 p ((off + 1) * 1<bytes>) <<< 8)
let private rdU32LE (p: KPtr) (off: int) =
    kRd8 p (off * 1<bytes>)
    ||| (kRd8 p ((off + 1) * 1<bytes>) <<< 8)
    ||| (kRd8 p ((off + 2) * 1<bytes>) <<< 16)
    ||| (kRd8 p ((off + 3) * 1<bytes>) <<< 24)

let private fat32ReadSec (v: Fat32Vol) (lba: int) : bool =
    bdevIo64 v.Handle BDEV_READ (int64 lba) 1 v.DmaBuf 0 = 0

let private fat32NextClus (v: Fat32Vol) (clus: int) : int =
    let off = clus * 4
    let sec = v.FatStart + (off / 512)
    if not (fat32ReadSec v sec) then 0x0FFFFFFF
    else rdU32LE v.DmaPtr (off % 512) &&& 0x0FFFFFFF

let private openFirstFat32 () : Fat32Vol option =
    let mutable found : Fat32Vol option = None
    let mutable i = 0
    while found.IsNone && i < partCount do
        let k = partKind i
        if k = PART_ESP || k = PART_RAW_FAT || k = PART_MBR_FAT || k = PART_TEST_FAT then
            let h = bdevOpen i
            if h > 0 then
                let dma = bdevBufAlloc 512
                if dma > 0 then
                    let p = bufAddrK (bufH dma)
                    if bdevIo64 h BDEV_READ 0L 1 dma 0 = 0
                       && kRd8 p 510<bytes> = 0x55 && kRd8 p 511<bytes> = 0xAA then
                        let bps = rdU16LE p 11
                        let spc = kRd8 p 13<bytes>
                        let rsvd = rdU16LE p 14
                        let nfats = kRd8 p 16<bytes>
                        let fsz32 = rdU32LE p 36
                        let root = rdU32LE p 44
                        if bps = 512 && spc > 0 && nfats > 0 && fsz32 > 0 && root >= 2 then
                            found <- Some {
                                Handle = h
                                DmaBuf = dma
                                DmaPtr = p
                                FatStart = rsvd
                                DataStart = rsvd + nfats * fsz32
                                Spc = spc
                                RootClus = root
                            }
                    if found.IsNone then
                        bdevBufFree dma
                        bdevClose h
                else
                    bdevClose h
        i <- i + 1
    found

let private closeFat32 (v: Fat32Vol) =
    bdevBufFree v.DmaBuf
    bdevClose v.Handle

let private shortName83 (p: KPtr) (off: int) : string =
    let mutable baseName = ""
    for i = 0 to 7 do
        let c = kRd8 p ((off + i) * 1<bytes>)
        if c <> 32 then baseName <- baseName + string (char c)
    let mutable ext = ""
    for i = 0 to 2 do
        let c = kRd8 p ((off + 8 + i) * 1<bytes>)
        if c <> 32 then ext <- ext + string (char c)
    if ext.Length > 0 then baseName + "." + ext else baseName

let private upperAscii (s: string) : string =
    let mutable out = ""
    for i = 0 to s.Length - 1 do
        let c = int s.[i]
        if c >= 97 && c <= 122 then out <- out + string (char (c - 32))
        else out <- out + s.Substring(i, 1)
    out

let private splitPath (path: string) : string list =
    let mutable parts : string list = []
    let mutable cur = ""
    for i = 0 to path.Length - 1 do
        let c = path.[i]
        if c = '/' || c = '\\' then
            if cur.Length > 0 then
                parts <- cur :: parts
                cur <- ""
        else cur <- cur + path.Substring(i, 1)
    if cur.Length > 0 then parts <- cur :: parts
    List.rev parts

let private fat32FindEntry (v: Fat32Vol) (dirClus: int) (targetUpper: string) : (bool * int * int) option =
    let mutable clus = dirClus
    let mutable found : (bool * int * int) option = None
    let mutable steps = 0
    while found.IsNone && clus >= 2 && clus < 0x0FFFFFF8 && steps < 256 do
        let baseLba = v.DataStart + (clus - 2) * v.Spc
        let mutable s = 0
        while found.IsNone && s < v.Spc do
            if fat32ReadSec v (baseLba + s) then
                let mutable off = 0
                while found.IsNone && off < 512 do
                    let first = kRd8 v.DmaPtr (off * 1<bytes>)
                    if first = 0 then
                        steps <- 999
                        s <- v.Spc
                        off <- 512
                    elif first <> 0xE5 then
                        let attr = kRd8 v.DmaPtr ((off + 11) * 1<bytes>)
                        if attr <> 0x0F && (attr &&& 0x08) = 0 then
                            let nm = upperAscii (shortName83 v.DmaPtr off)
                            if nm = targetUpper then
                                let hi = rdU16LE v.DmaPtr (off + 20)
                                let lo = rdU16LE v.DmaPtr (off + 26)
                                let sz = rdU32LE v.DmaPtr (off + 28)
                                found <- Some ((attr &&& 0x10) <> 0, (hi <<< 16) ||| lo, sz)
                    off <- off + 32
            s <- s + 1
        if found.IsNone && steps < 256 then
            clus <- fat32NextClus v clus
            steps <- steps + 1
    found

let private fat32Resolve (v: Fat32Vol) (path: string) : (bool * int * int) option =
    let parts = splitPath path
    match parts with
    | [] -> Some (true, v.RootClus, 0)
    | _ ->
        let mutable cur : (bool * int * int) option = Some (true, v.RootClus, 0)
        for part in parts do
            match cur with
            | Some (true, clus, _) ->
                cur <- fat32FindEntry v clus (upperAscii part)
            | _ -> cur <- None
        cur

let private fsLsText (path: string) : string =
    match openFirstFat32 () with
    | None -> "no FAT32 filesystem mounted\n"
    | Some v ->
        try
            match fat32Resolve v path with
            | None -> "not found: " + path + "\n"
            | Some (false, _, sz) -> path + " (" + intToDec sz + " bytes)\n"
            | Some (true, dirClus, _) ->
                let mutable out = ""
                let mutable clus = if dirClus = 0 then v.RootClus else dirClus
                let mutable steps = 0
                let mutable eod = false
                while not eod && clus >= 2 && clus < 0x0FFFFFF8 && steps < 64 do
                    let baseLba = v.DataStart + (clus - 2) * v.Spc
                    let mutable s = 0
                    while not eod && s < v.Spc do
                        if fat32ReadSec v (baseLba + s) then
                            let mutable off = 0
                            while not eod && off < 512 do
                                let first = kRd8 v.DmaPtr (off * 1<bytes>)
                                if first = 0 then eod <- true
                                elif first <> 0xE5 then
                                    let attr = kRd8 v.DmaPtr ((off + 11) * 1<bytes>)
                                    if attr <> 0x0F && (attr &&& 0x08) = 0 then
                                        let nm = shortName83 v.DmaPtr off
                                        let isDir = (attr &&& 0x10) <> 0
                                        let sz = rdU32LE v.DmaPtr (off + 28)
                                        out <- out + nm + (if isDir then "/\n" else "  (" + intToDec sz + ")\n")
                                off <- off + 32
                        s <- s + 1
                    if not eod then
                        clus <- fat32NextClus v clus
                        steps <- steps + 1
                if out.Length = 0 then "(empty)\n" else out
        finally
            closeFat32 v

let private fsCatText (path: string) : string =
    match openFirstFat32 () with
    | None -> "no FAT32 filesystem mounted\n"
    | Some v ->
        try
            match fat32Resolve v path with
            | None -> "not found: " + path + "\n"
            | Some (true, _, _) -> "error: is a directory: " + path + "\n"
            | Some (false, firstClus, fileSize) ->
                if fileSize <= 0 then ""
                else
                    let limit = if fileSize > 16384 then 16384 else fileSize
                    let buf = Array.zeroCreate<byte> limit
                    let mutable copied = 0
                    let mutable clus = firstClus
                    let mutable steps = 0
                    while copied < limit && clus >= 2 && clus < 0x0FFFFFF8 && steps < 256 do
                        let baseLba = v.DataStart + (clus - 2) * v.Spc
                        let mutable s = 0
                        while copied < limit && s < v.Spc do
                            if fat32ReadSec v (baseLba + s) then
                                let mutable off = 0
                                while copied < limit && off < 512 do
                                    buf.[copied] <- byte (kRd8 v.DmaPtr (off * 1<bytes>))
                                    copied <- copied + 1
                                    off <- off + 1
                            s <- s + 1
                        clus <- fat32NextClus v clus
                        steps <- steps + 1
                    let text = bytesToAscii buf 0 copied
                    if fileSize > limit then text + "\n...(truncated)\n"
                    else text
        finally
            closeFat32 v

// ============================================================================
// Root Dinah evaluator (expressions, let bindings, lists, root capabilities)
// ============================================================================

type private DVal =
    | DVUnit
    | DVInt of int64
    | DVBool of bool
    | DVStr of string
    | DVList of DVal list

let rec private formatVal (v: DVal) : string =
    match v with
    | DVUnit -> ""
    | DVInt n -> i64ToDec n
    | DVBool b -> if b then "true" else "false"
    | DVStr s -> s
    | DVList items ->
        let mutable out = "["
        let mutable first = true
        for item in items do
            if not first then out <- out + ", "
            out <- out + formatVal item
            first <- false
        out + "]"

let private capsHelpText () : string =
    "Root Dinah capabilities:\n"
    + "  help() / caps()             list granted capabilities & methods\n"
    + "  sys.uptime()                system uptime (ms / s)\n"
    + "  sys.mem()                   free and total RAM\n"
    + "  sys.cpus()                  online CPU count\n"
    + "  sys.procs()                 process table\n"
    + "  sys.pci()                   enumerated PCI devices\n"
    + "  logs.tail(n) / sys.log(n)   current boot (1-200 records)\n"
    + "  logs.follow()               live until Ctrl+C (standalone command)\n"
    + "  logs.errors()               latest errors and fatal records\n"
    + "  logs.filter(\"iwl\")          select subsystem or group\n"
    + "  logs.previous() / logs.crash()    previous boot / crash report\n"
    + "  Log snapshots return at most 200 records.\n"
    + "  sys.reboot()                reboot system\n"
    + "  sys.poweroff()              ACPI S5 power off\n"
    + "  net.info()                  network interfaces & IP config\n"
    + "  net.dhcp()                  refresh DHCP / IP status\n"
    + "  net.ping(\"ip\")              ICMP echo ping\n"
    + "  disks.list()                registered block devices\n"
    + "  disks.partitions([dev])     partition table\n"
    + "  disks.info()                combined disk & partition summary\n"
    + "  fs.ls(\"/\")                  list FAT32 directory\n"
    + "  fs.cat(\"/PATH\")             read FAT32 file\n"
    + "  wifi.status()               Wi-Fi adapter & link status\n"
    + "  wifi.scan()                 trigger Wi-Fi scan / show cached BSSs\n"
    + "  wifi.connect(\"ssid\",\"pw\")   connect to Wi-Fi network\n"
    + "  wifi.disconnect()           disconnect from Wi-Fi network\n"
    + "  exit / quit                 close SSH session\n"
    + "Language: let x = expr; ints, strings, lists, + - * / == != < <= > >=\n"

type private DinahEnv = {
    Nm: NetConnMgr
    Vars: ResizeArray<string * DVal>
    mutable ShouldExit: bool
    mutable PendingReboot: bool
    mutable PendingPoweroff: bool
}

let private lookupVar (env: DinahEnv) (name: string) : DVal option =
    let mutable found : DVal option = None
    let mutable i = env.Vars.Count - 1
    while i >= 0 && found.IsNone do
        let (k, v) = env.Vars.[i]
        if k = name then found <- Some v
        i <- i - 1
    found

let private setVar (env: DinahEnv) (name: string) (v: DVal) =
    let mutable idx = -1
    for i = 0 to env.Vars.Count - 1 do
        if fst env.Vars.[i] = name then idx <- i
    if idx >= 0 then env.Vars.[idx] <- (name, v)
    else env.Vars.Add (name, v)

let private invokeCap (env: DinahEnv) (name: string) (args: DVal list) : Result<DVal, string> =
    if name = "help" || name = "caps" then
        Ok (DVStr (capsHelpText ()))
    elif name = "exit" || name = "quit" then
        env.ShouldExit <- true
        Ok (DVStr "bye\n")
    elif name = "sys.uptime" then
        let ms = int64 (nowMs ())
        let sec = ms / 1000L
        Ok (DVStr (i64ToDec sec + "s (" + i64ToDec ms + "ms)\n"))
    elif name = "sys.mem" then
        let freeP = pageFreeCount ()
        let freeMiB = (int64 freeP * 4096L) / 1048576L
        let totalMiB = totalUsableRamMiB ()
        Ok (DVStr ("free=" + i64ToDec freeMiB + "MiB (" + intToDec freeP + " pages) total=" + i64ToDec totalMiB + "MiB\n"))
    elif name = "sys.cpus" then
        Ok (DVStr ("online=" + intToDec smpCpusOnline + " madt=" + intToDec acpiCpuCount + "\n"))
    elif name = "sys.procs" then
        Ok (DVStr (sysProcsText ()))
    elif name = "sys.pci" then
        Ok (DVStr (sysPciText ()))
    elif name = "sys.log" || name = "logs.tail" then
        match args with
        | [DVInt k] when k > 0L && k <= int64 DinahLogs.maxRows ->
            Ok (DVStr (logSnapshot (DinahLogs.Tail (int k))))
        | [] when name = "sys.log" -> Ok (DVStr (logSnapshot (DinahLogs.Tail 40)))
        | _ -> Error "usage: logs.tail(n), n = 1-200"
    elif name = "logs.filter" then
        match args with
        | [DVStr s] when (trim s).Length > 0 -> Ok (DVStr (logSnapshot (DinahLogs.Filter (trim s))))
        | _ -> Error "usage: logs.filter(\"iwl\")"
    elif name = "logs.follow" then
        Error "run logs.follow() as a standalone command"
    elif name = "logs.errors" || name = "logs.previous" || name = "logs.crash" then
        match args with
        | [] ->
            let query = if name = "logs.errors" then DinahLogs.Errors elif name = "logs.previous" then DinahLogs.Previous else DinahLogs.Crash
            Ok (DVStr (logSnapshot query))
        | _ -> Error ("usage: " + name + "()")
    elif name = "sys.reboot" then
        env.PendingReboot <- true
        env.ShouldExit <- true
        Ok (DVStr "rebooting...\n")
    elif name = "sys.poweroff" then
        env.PendingPoweroff <- true
        env.ShouldExit <- true
        Ok (DVStr "powering off...\n")
    elif name = "net.info" then
        Ok (DVStr (queryNetInfo env.Nm))
    elif name = "net.dhcp" then
        WifiMgr.requestDhcp ()
        Ok (DVStr ("dhcp refresh requested\n" + WifiMgr.formatStatusText ()))
    elif name = "net.ping" then
        match args with
        | DVStr ip :: _ -> Ok (DVStr (runNetPing env.Nm ip))
        | _ -> Error "usage: net.ping(\"10.0.2.2\")"
    elif name = "disks.list" then
        Ok (DVStr (disksListText ()))
    elif name = "disks.partitions" then
        match args with
        | DVInt dev :: _ -> Ok (DVStr (disksPartitionsText (int dev)))
        | _ -> Ok (DVStr (disksPartitionsText -1))
    elif name = "disks.info" then
        Ok (DVStr (disksListText () + "\n" + disksPartitionsText -1))
    elif name = "fs.ls" then
        let path =
            match args with
            | DVStr p :: _ -> p
            | _ -> "/"
        Ok (DVStr (fsLsText path))
    elif name = "fs.cat" then
        match args with
        | DVStr p :: _ -> Ok (DVStr (fsCatText p))
        | _ -> Error "usage: fs.cat(\"/PATH\")"
    elif name = "wifi.status" then
        let st = WifiMgr.formatStatusText ()
        Ok (DVStr (if WifiMgr.hasAdapter () then st else st + "\n" + wifiStatusText ()))
    elif name = "wifi.scan" then
        WifiMgr.requestScan ()
        Ok (DVStr ("scan triggered\n" + WifiMgr.formatScanText ()))
    elif name = "wifi.connect" then
        match args with
        | DVStr ssid :: DVStr pass :: _ ->
            WifiMgr.requestConnect ssid pass
            Ok (DVStr ("connecting to " + ssid + "\n"))
        | DVStr ssid :: _ ->
            WifiMgr.requestConnect ssid ""
            Ok (DVStr ("connecting to " + ssid + " (open)\n"))
        | _ -> Error "usage: wifi.connect(\"ssid\", \"passphrase\")"
    elif name = "wifi.disconnect" then
        WifiMgr.requestDisconnect ()
        Ok (DVStr "disconnect requested\n")
    elif name = "len" then
        match args with
        | DVStr s :: _ -> Ok (DVInt (int64 s.Length))
        | DVList xs :: _ -> Ok (DVInt (int64 xs.Length))
        | _ -> Error "len expects string or list"
    else
        Error ("unknown function: " + name)

// Tokenizer & recursive-descent parser for Root Dinah
type private Parser = {
    Src: string
    mutable Pos: int
}

let private pSkipWs (p: Parser) =
    while p.Pos < p.Src.Length && isSpace p.Src.[p.Pos] do
        p.Pos <- p.Pos + 1

let private pPeek (p: Parser) : char =
    pSkipWs p
    if p.Pos < p.Src.Length then p.Src.[p.Pos] else '\000'

let private pMatchStr (p: Parser) (tok: string) : bool =
    pSkipWs p
    if p.Pos + tok.Length > p.Src.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < tok.Length do
            if p.Src.[p.Pos + i] <> tok.[i] then ok <- false
            i <- i + 1
        if ok then p.Pos <- p.Pos + tok.Length
        ok

let private isIdentStart (c: char) =
    (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c = '_'

let private isIdentChar (c: char) =
    isIdentStart c || (c >= '0' && c <= '9') || c = '.'

let private pReadIdent (p: Parser) : string =
    pSkipWs p
    let start = p.Pos
    while p.Pos < p.Src.Length && isIdentChar p.Src.[p.Pos] do
        p.Pos <- p.Pos + 1
    p.Src.Substring(start, p.Pos - start)

let private pReadString (p: Parser) : Result<string, string> =
    pSkipWs p
    if p.Pos >= p.Src.Length || p.Src.[p.Pos] <> '"' then Error "expected '\"'"
    else
        p.Pos <- p.Pos + 1
        let mutable out = ""
        let mutable closed = false
        let mutable err : string option = None
        while not closed && err.IsNone && p.Pos < p.Src.Length do
            let c = p.Src.[p.Pos]
            p.Pos <- p.Pos + 1
            if c = '"' then closed <- true
            elif c = '\\' then
                if p.Pos >= p.Src.Length then err <- Some "unterminated escape"
                else
                    let esc = p.Src.[p.Pos]
                    p.Pos <- p.Pos + 1
                    if esc = 'n' then out <- out + "\n"
                    elif esc = 'r' then out <- out + "\r"
                    elif esc = 't' then out <- out + "\t"
                    elif esc = '\\' then out <- out + "\\"
                    elif esc = '"' then out <- out + "\""
                    else out <- out + string esc
            else
                out <- out + string c
        match err with
        | Some e -> Error e
        | None when not closed -> Error "unterminated string"
        | None -> Ok out

let private pReadInt (p: Parser) : Result<int64, string> =
    pSkipWs p
    let mutable neg = false
    if p.Pos < p.Src.Length && p.Src.[p.Pos] = '-' then
        neg <- true
        p.Pos <- p.Pos + 1
    if p.Pos + 1 < p.Src.Length && p.Src.[p.Pos] = '0' && (p.Src.[p.Pos + 1] = 'x' || p.Src.[p.Pos + 1] = 'X') then
        p.Pos <- p.Pos + 2
        let mutable v = 0L
        let mutable digits = 0
        let mutable go = true
        while go && p.Pos < p.Src.Length do
            let c = int p.Src.[p.Pos]
            let d =
                if c >= 48 && c <= 57 then c - 48
                elif c >= 97 && c <= 102 then c - 87
                elif c >= 65 && c <= 70 then c - 55
                else -1
            if d < 0 then
                go <- false
            else
                v <- (v <<< 4) ||| int64 d
                digits <- digits + 1
                p.Pos <- p.Pos + 1
        if digits = 0 then Error "invalid hex literal"
        else Ok (if neg then -v else v)
    else
        let mutable v = 0L
        let mutable digits = 0
        let mutable go = true
        while go && p.Pos < p.Src.Length do
            let c = p.Src.[p.Pos]
            if c >= '0' && c <= '9' then
                v <- v * 10L + int64 (int c - 48)
                digits <- digits + 1
                p.Pos <- p.Pos + 1
            else go <- false
        if digits = 0 then Error "expected integer"
        else Ok (if neg then -v else v)

let rec private parseExpr (env: DinahEnv) (p: Parser) : Result<DVal, string> =
    parseCmp env p

and private parseCmp (env: DinahEnv) (p: Parser) : Result<DVal, string> =
    match parseAdd env p with
    | Error e -> Error e
    | Ok lhs ->
        let mutable cur = lhs
        let mutable err : string option = None
        let mutable go = true
        while go && err.IsNone do
            let op =
                if pMatchStr p "==" then "=="
                elif pMatchStr p "!=" then "!="
                elif pMatchStr p "<=" then "<="
                elif pMatchStr p ">=" then ">="
                elif pMatchStr p "<" then "<"
                elif pMatchStr p ">" then ">"
                else ""
            if op.Length = 0 then go <- false
            else
                match parseAdd env p with
                | Error e -> err <- Some e
                | Ok rhs ->
                    match op, cur, rhs with
                    | "==", DVInt a, DVInt b -> cur <- DVBool (a = b)
                    | "==", DVStr a, DVStr b -> cur <- DVBool (a = b)
                    | "==", DVBool a, DVBool b -> cur <- DVBool (a = b)
                    | "!=", DVInt a, DVInt b -> cur <- DVBool (a <> b)
                    | "!=", DVStr a, DVStr b -> cur <- DVBool (a <> b)
                    | "!=", DVBool a, DVBool b -> cur <- DVBool (a <> b)
                    | "<", DVInt a, DVInt b -> cur <- DVBool (a < b)
                    | "<=", DVInt a, DVInt b -> cur <- DVBool (a <= b)
                    | ">", DVInt a, DVInt b -> cur <- DVBool (a > b)
                    | ">=", DVInt a, DVInt b -> cur <- DVBool (a >= b)
                    | _ -> err <- Some ("invalid operands for " + op)
        match err with
        | Some e -> Error e
        | None -> Ok cur

and private parseAdd (env: DinahEnv) (p: Parser) : Result<DVal, string> =
    match parseMul env p with
    | Error e -> Error e
    | Ok lhs ->
        let mutable cur = lhs
        let mutable err : string option = None
        let mutable go = true
        while go && err.IsNone do
            if pMatchStr p "+" then
                match parseMul env p with
                | Error e -> err <- Some e
                | Ok rhs ->
                    match cur, rhs with
                    | DVInt a, DVInt b -> cur <- DVInt (a + b)
                    | DVStr a, DVStr b -> cur <- DVStr (a + b)
                    | DVStr a, other -> cur <- DVStr (a + formatVal other)
                    | other, DVStr b -> cur <- DVStr (formatVal other + b)
                    | _ -> err <- Some "invalid operands for +"
            elif pMatchStr p "-" then
                match parseMul env p with
                | Error e -> err <- Some e
                | Ok rhs ->
                    match cur, rhs with
                    | DVInt a, DVInt b -> cur <- DVInt (a - b)
                    | _ -> err <- Some "invalid operands for -"
            else go <- false
        match err with
        | Some e -> Error e
        | None -> Ok cur

and private parseMul (env: DinahEnv) (p: Parser) : Result<DVal, string> =
    match parsePrimary env p with
    | Error e -> Error e
    | Ok lhs ->
        let mutable cur = lhs
        let mutable err : string option = None
        let mutable go = true
        while go && err.IsNone do
            if pMatchStr p "*" then
                match parsePrimary env p with
                | Error e -> err <- Some e
                | Ok rhs ->
                    match cur, rhs with
                    | DVInt a, DVInt b -> cur <- DVInt (a * b)
                    | _ -> err <- Some "invalid operands for *"
            elif pMatchStr p "/" then
                match parsePrimary env p with
                | Error e -> err <- Some e
                | Ok rhs ->
                    match cur, rhs with
                    | DVInt _, DVInt 0L -> err <- Some "division by zero"
                    | DVInt a, DVInt b -> cur <- DVInt (a / b)
                    | _ -> err <- Some "invalid operands for /"
            else go <- false
        match err with
        | Some e -> Error e
        | None -> Ok cur

and private parsePrimary (env: DinahEnv) (p: Parser) : Result<DVal, string> =
    let c = pPeek p
    if c = '"' then
        match pReadString p with
        | Ok s -> Ok (DVStr s)
        | Error e -> Error e
    elif c = '(' then
        p.Pos <- p.Pos + 1
        match parseExpr env p with
        | Error e -> Error e
        | Ok v ->
            if pMatchStr p ")" then Ok v else Error "expected ')'"
    elif c = '[' then
        p.Pos <- p.Pos + 1
        let mutable items : DVal list = []
        let mutable err : string option = None
        if not (pMatchStr p "]") then
            let mutable more = true
            while more && err.IsNone do
                match parseExpr env p with
                | Error e -> err <- Some e
                | Ok v ->
                    items <- v :: items
                    if pMatchStr p "," then ()
                    elif pMatchStr p "]" then more <- false
                    else err <- Some "expected ',' or ']'"
        match err with
        | Some e -> Error e
        | None -> Ok (DVList (List.rev items))
    elif (c >= '0' && c <= '9') || c = '-' then
        match pReadInt p with
        | Ok n -> Ok (DVInt n)
        | Error e -> Error e
    elif isIdentStart c then
        let ident = pReadIdent p
        if pMatchStr p "(" then
            let mutable args : DVal list = []
            let mutable err : string option = None
            if not (pMatchStr p ")") then
                let mutable more = true
                while more && err.IsNone do
                    match parseExpr env p with
                    | Error e -> err <- Some e
                    | Ok v ->
                        args <- v :: args
                        if pMatchStr p "," then ()
                        elif pMatchStr p ")" then more <- false
                        else err <- Some "expected ',' or ')'"
            match err with
            | Some e -> Error e
            | None -> invokeCap env ident (List.rev args)
        elif ident = "true" then Ok (DVBool true)
        elif ident = "false" then Ok (DVBool false)
        elif ident = "help" || ident = "caps" then invokeCap env ident []
        elif ident = "exit" || ident = "quit" then invokeCap env ident []
        else
            match lookupVar env ident with
            | Some v -> Ok v
            | None -> Error ("unbound identifier: " + ident)
    else
        Error "unexpected token"

let private evalProgram (env: DinahEnv) (input: string) : string * int =
    let t = trim input
    if t.Length = 0 then ("", 0)
    else
        let p = { Src = t; Pos = 0 }
        let mutable lastOut = ""
        let mutable exitCode = 0
        let mutable done_ = false
        while not done_ && not env.ShouldExit do
            pSkipWs p
            if p.Pos >= p.Src.Length then done_ <- true
            elif pMatchStr p ";" then ()
            else
                let saved = p.Pos
                let res =
                    if pMatchStr p "let" && p.Pos < p.Src.Length && isSpace p.Src.[p.Pos] then
                        pSkipWs p
                        if not (isIdentStart (pPeek p)) then Error "expected identifier after let"
                        else
                            let name = pReadIdent p
                            if not (pMatchStr p "=") then Error "expected '=' after let name"
                            else
                                match parseExpr env p with
                                | Error e -> Error e
                                | Ok v ->
                                    setVar env name v
                                    Ok v
                    else
                        p.Pos <- saved
                        parseExpr env p
                match res with
                | Ok v ->
                    let s = formatVal v
                    if s.Length > 0 then
                        lastOut <- if s.[s.Length - 1] = '\n' then s else s + "\n"
                | Error e ->
                    lastOut <- "error: " + e + "\n"
                    exitCode <- 1
                    done_ <- true
                if not done_ && not env.ShouldExit then
                    if pMatchStr p ";" then ()
                    elif p.Pos < p.Src.Length then
                        pSkipWs p
                        if p.Pos < p.Src.Length then
                            lastOut <- "error: unexpected trailing input\n"
                            exitCode <- 1
                            done_ <- true
        (lastOut, exitCode)

// ============================================================================
// SSHD service proc
// ============================================================================

// Called only by the authenticated shell/exec channel. Let the SSH packet
// reader handle incoming data first, including already-buffered Ctrl+C.
let private tryLogStream (nm: NetConnMgr) (sockId: int64) (line: string) : (unit -> string option) option =
    let p = { Src = line; Pos = 0 }
    if not (pMatchStr p "logs.follow" && pMatchStr p "(" && pMatchStr p ")") then None
    else
        pMatchStr p ";" |> ignore
        pSkipWs p
        if p.Pos <> line.Length then None
        else
            let logs = DinahLogs.readOnly
            let cursor = logs.Start DinahLogs.Follow
            let net = netRecvEvent nm.Ep
            let next () =
                let mutable waiting = true
                let mutable batch = None
                while waiting && not nm.Disconnected do
                    match findSock nm sockId with
                    | Some s when s.RxChunks.Count = 0 && not s.Eof && not s.Closed ->
                        let ready = Choose(net, Wrap(logs.Ready cursor, fun _ -> 0))
                        let h = syncUntil ready deadlineNever
                        if h = ENDPOINT_CLOSED then nm.Disconnected <- true
                        elif h > 0 then
                            if netTake nm.Ep h = 1 then handleNetMsg nm h
                        elif logs.Step cursor then
                            batch <- Some (DinahLogs.takeText cursor)
                            waiting <- false
                    | _ -> waiting <- false
                batch
            Some next

let private sshdProc (ep: NetEndpoint, cfg: Config) =
    installCryptoBackend ()
    let (hostPubBlob, hostPrivKey) = RbtServer.generateEd25519HostKeyPair ()
    let hostFp = RbtServer.formatFingerprintSha256 hostPubBlob
    let authKeyBlob =
        if cfg.AuthorizedKeyLine.Length > 0 then
            RbtServer.parseAuthorizedEd25519Key cfg.AuthorizedKeyLine
        else None

    let socks = Array.init 16 (fun _ -> { SockId = -1L; Eof = false; Closed = false; RxOff = 0; InFlight = 0; RxChunks = ResizeArray<byte[]>() })
    let nm = {
        Ep = ep
        Socks = socks
        AcceptQueue = ResizeArray<struct (int64 * uint32 * int)>()
        OpenAck = false
        Disconnected = false
        ListenReady = false
        ListenSock = -1L
        ListenStatus = -1L
        PingReady = false
        PingStatus = -1L
        PingRttUs = 0L
        PingIp = 0u
        StatusReady = false
        StatusNd = 0
        StatusBdf = 0
        StatusIp = 0u
        StatusPrefix = 0
        StatusGw = 0u
        StatusMbps = 0
        StatusCfg = -1
        StatusDevs = 0
    }

    // Open session with netsvc
    if netOpen nm.Ep <> 1 then
        putS "[SSHD] FAIL: netOpen\n"
    else
        let openLim = deadlineInMs 5000L<ms>
        while not nm.OpenAck && not nm.Disconnected && not (deadlinePassed openLim) do
            waitNet nm openLim
        if not nm.OpenAck then
            putS "[SSHD] FAIL: netOpen timeout\n"
        else
            let h = netMsgAlloc nmTcpListen
            if h <= 0 then
                putS "[SSHD] FAIL: netMsgAlloc\n"
            else
                let mutable m = netMsgOf h
                m.port <- int64 cfg.Port
                if netSend nm.Ep h <> 1 then
                    bufRelease h
                    putS "[SSHD] FAIL: listen send\n"
                else
                    let lim = deadlineInMs 5000L<ms>
                    while not nm.ListenReady && not nm.Disconnected && not (deadlinePassed lim) do
                        waitNet nm lim
                    if not nm.ListenReady || nm.ListenStatus <> 0L then
                        putS "[SSHD] FAIL: listen status="
                        putd (int nm.ListenStatus)
                        nl ()
                    else
                        putS "[SSHD] listening :"
                        putd cfg.Port
                        putS " hostkey "
                        putS hostFp
                        nl ()

                        let serverCfg : RbtServerConfig = {
                            ServerVersion = RbtServer.DefaultServerVersion
                            HostKeyPublicBlob = hostPubBlob
                            HostKeyEd25519PrivateKey = hostPrivKey
                            Username = cfg.Username
                            Password = Some cfg.Password
                            AuthorizedKeyBlob = authKeyBlob
                            MaxAuthAttempts = 6
                            Banner = "rbt-os Root Dinah REPL\nType help() for capabilities, exit to disconnect.\n"
                            Prompt = "dinah# "
                        }

                        while not nm.Disconnected do
                            if nm.AcceptQueue.Count = 0 then
                                waitNet nm deadlineNever
                            else
                                let struct (clientSock, clientIp, clientPort) = nm.AcceptQueue.[0]
                                nm.AcceptQueue.RemoveAt 0
                                putS "[SSHD] conn from "
                                putS (ipToStr clientIp)
                                putS ":"
                                putd clientPort
                                nl ()

                                let env = {
                                    Nm = nm
                                    Vars = ResizeArray<string * DVal>()
                                    ShouldExit = false
                                    PendingReboot = false
                                    PendingPoweroff = false
                                }
                                let cbs : RbtServerCallbacks = {
                                    EvalLine = fun line ->
                                        let (out, _) = evalProgram env line
                                        (out, env.ShouldExit)
                                    EvalExec = fun cmd ->
                                        evalProgram env cmd
                                }

                                let io = makeTransport nm clientSock
                                match RbtServer.runStreamingSession io serverCfg cbs (tryLogStream nm clientSock) with
                                | Ok user ->
                                    putS "[SSHD] session ended user="
                                    putS user
                                    nl ()
                                | Error err ->
                                    putS "[SSHD] session error: "
                                    putS err
                                    nl ()

                                if env.PendingReboot then acpiReboot ()
                                if env.PendingPoweroff then acpiPoweroff ()

/// Spawn the SSH-2 server proc with an explicit Config (no fw_cfg access).
let startWithConfig (ep: NetEndpoint) (cfg: Config) : int64<procidentity> =
    let owner =
        spawnWithEndpointWiring "sshd" 0 (heapSize 8388608L<bytes>) 131072L<bytes>
            (fun child ->
                let moved = netMoveEndpoint ep child false
                if netEndpointValid moved then Some (moved, cfg) else None)
            sshdProc
    if int64 owner = 0L then
        putS "[SSHD] FAIL: spawn\n"
    owner

/// Read fw_cfg boot config and spawn the SSH-2 server proc on port 22.
let start (ep: NetEndpoint) : int64<procidentity> =
    let cfg = readBootConfig ()
    startWithConfig ep cfg
