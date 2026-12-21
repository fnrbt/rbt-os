#load "../user/ssh_term/Transport.fs"
#load "../user/ssh_term/TermCore.fs"
#load "../user/ssh_term/Config.fs"
#r "../../rbt-term/src/Rbt.Term/bin/Release/net10.0/Rbt.Term.dll"

open System
open System.Text
open SshTerm.Transport
open SshTerm.TermCore
open SshTerm.Config
open Rbt.Term
open Rbt.Term.Protocol

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
        printfn "  PASS: %s" name
    else
        failed <- failed + 1
        eprintfn "  FAIL: %s" name

printfn "=== 1. VT Parsing & Screen Operations ==="
let doc = createDocument 40 10 16
feedAscii doc "Hello, \x1b[1mWorld\x1b[0m!"
check "row 0 text" (rowText doc 0 = "Hello, World!")
check "bold flag on W" (((cellAt doc 7 0).Flags &&& FlagBold) <> 0)
check "bold cleared on !" (((cellAt doc 12 0).Flags &&& FlagBold) = 0)
check "dirty row tracked" (hasDirty doc)
clearDirty doc
check "dirty row cleared" (not (hasDirty doc))

// Cursor positioning & erase line
feedAscii doc "\x1b[3;5HABCDE\x1b[3;7H\x1b[K"
check "CUP + EL" (rowText doc 2 = "    AB")

// OSC window title
feedAscii doc "\x1b]2;rbt-ssh-session\x07"
check "OSC 2 title parsed (BEL)" (doc.Title = "rbt-ssh-session")
feedAscii doc "\x1b]0;alt-title\x1b\\"
check "OSC 0 title parsed (ST)" (doc.Title = "alt-title")

// Alt screen buffer preserves primary
feedAscii doc "\x1b[?1049hALT-ONLY"
check "alt screen mode bit set" ((doc.Modes &&& ModeAltScreen) <> 0)
check "alt screen text" (rowText doc 0 = "ALT-ONLY")
feedAscii doc "\x1b[?1049l"
check "alt screen mode cleared" ((doc.Modes &&& ModeAltScreen) = 0)
check "primary screen restored" (rowText doc 0 = "Hello, World!")

// UTF-8 decoding (e.g. U+2500 box drawing ─)
let utf8Box = [| 0xE2uy; 0x94uy; 0x80uy |]
feedAscii doc "\x1b[5;1H"
feedBytes doc utf8Box 0 utf8Box.Length
check "UTF-8 3-byte codepoint decoded" ((cellAt doc 0 4).CodePoint = 0x2500)

// Scrollback ring buffer
let sbDoc = createDocument 20 3 4
feedAscii sbDoc "L1\r\nL2\r\nL3\r\nL4\r\nL5"
check "scrollback captured" (sbDoc.ScrollbackCount >= 2)
check "bottom line after scroll" (rowText sbDoc 2 = "L5")

printfn "\n=== 2. ANSI Colors (16 / 256 / 24-bit RGB) ==="
let cDoc = createDocument 40 4 0
feedAscii cDoc "\x1b[31mR\x1b[92mG\x1b[38;5;208mO\x1b[38;2;12;34;56mT\x1b[48;2;1;2;3mB\x1b[0mN"
check "ANSI red fg indexed=1" ((cellAt cDoc 0 0).Fg = TermColor.Indexed 1)
check "ANSI bright green fg indexed=10" ((cellAt cDoc 1 0).Fg = TermColor.Indexed 10)
check "xterm 256 fg indexed=208" ((cellAt cDoc 2 0).Fg = TermColor.Indexed 208)
check "truecolor fg rgb(12,34,56)" ((cellAt cDoc 3 0).Fg = TermColor.Rgb(12, 34, 56))
check "truecolor bg rgb(1,2,3)" ((cellAt cDoc 4 0).Bg = TermColor.Rgb(1, 2, 3))
check "truecolor argb conversion" (resolveColorArgb (cellAt cDoc 3 0).Fg 0 = 0xFF0C2238)
check "SGR reset restores default" ((cellAt cDoc 5 0).Fg = TermColor.Default && (cellAt cDoc 5 0).Bg = TermColor.Default)

printfn "\n=== 3. Keyboard Encoding ==="
check "Enter -> CR" (KeyEncoder.encodeKey 0 false false KeyEncoder.Enter = [| 0x0Duy |])
check "Backspace -> DEL" (KeyEncoder.encodeKey 0 false false KeyEncoder.Backspace = [| 0x7Fuy |])
check "Ctrl+C -> 0x03" (KeyEncoder.encodeKey 0 true false (KeyEncoder.CharKey 'c') = [| 0x03uy |])
check "Alt+x -> ESC x" (KeyEncoder.encodeKey 0 false true (KeyEncoder.CharKey 'x') = [| 0x1Buy; byte 'x' |])
check "Up normal -> ESC [ A" (KeyEncoder.encodeKey 0 false false KeyEncoder.Up = Encoding.ASCII.GetBytes "\x1b[A")
check "Up app cursor -> ESC O A" (KeyEncoder.encodeKey ModeAppCursorKeys false false KeyEncoder.Up = Encoding.ASCII.GetBytes "\x1bOA")
check "F5 -> ESC [ 15 ~" (KeyEncoder.encodeKey 0 false false (KeyEncoder.Fn 5) = Encoding.ASCII.GetBytes "\x1b[15~")
let pasteRaw = Encoding.ASCII.GetBytes "ls -la"
let pasteBr = KeyEncoder.encodePaste ModeBracketedPaste pasteRaw
check "bracketed paste wrap" (pasteBr = Encoding.ASCII.GetBytes "\x1b[200~ls -la\x1b[201~")

printfn "\n=== 4. ITermTransport & Protocol v2 Framing ==="
let lb = LoopbackTransport()
let tr = lb :> ITermTransport
check "loopback kind" (tr.Kind = Loopback)
check "loopback open" (tr.State = Open)
check "send ok" (tr.Send(Encoding.ASCII.GetBytes "uname -a\r") = Ok ())
check "resize ok" (tr.Resize(120, 40) = Ok ())
lb.PushInboundBytes(Encoding.ASCII.GetBytes "Linux\r\n")
match tr.TryReceive() with
| Some (Data b) -> check "inbound data received" (Encoding.ASCII.GetString b = "Linux\r\n")
| _ -> check "inbound data received" false
let outFrames = lb.DrainOutbound()
check "outbound captured data + resize" (outFrames.Length = 2)
tr.Close()
check "closed rejects send" (match tr.Send [| 1uy |] with Error _ -> true | Ok () -> false)

// ProtocolV2Framing round-trips
let helloJson = ProtocolV2Framing.encodeClientHello "rbt-os-ssh-term" 80 24 8 16
check "hello JSON contains hello type" (helloJson.Contains("\"type\":\"hello\""))
check "serverHello parse v2" (ProtocolV2Framing.tryParseServerHello """{"type":"serverHello","version":2,"caps":["images"]}""" = Ok 2)
check "serverHello rejects v99" (match ProtocolV2Framing.tryParseServerHello """{"type":"serverHello","version":99,"caps":[]}""" with Error _ -> true | Ok _ -> false)

let frames = [
    TermTransportFrame.Data (Encoding.ASCII.GetBytes "ssh-pty-data")
    TermTransportFrame.Resize (132, 43)
    TermTransportFrame.Ping 424242L
    TermTransportFrame.Pong 424242L
    TermTransportFrame.Close 0
]
for f in frames do
    let enc = ProtocolV2Framing.encodeFrame f
    // Check partial read returns None
    check "partial frame returns None" (ProtocolV2Framing.tryDecodeFrame enc 0 (enc.Length - 1) = Ok None)
    match ProtocolV2Framing.tryDecodeFrame enc 0 enc.Length with
    | Ok (Some (decoded, consumed)) ->
        check (sprintf "roundtrip %A" f) (decoded = f && consumed = enc.Length)
    | other ->
        check (sprintf "roundtrip %A (got %A)" f other) false

printfn "\n=== 5. Explicit SSH Config, Pinning & RFC 4254 Payloads ==="
check "parse user@10.0.2.2:2222" (parseTarget "user@10.0.2.2:2222" = Ok ("user", "10.0.2.2", 2222))
check "parse default port 22" (parseTarget "dave@example.org" = Ok ("dave", "example.org", 22))
check "reject missing @" (match parseTarget "10.0.2.2:2222" with Error _ -> true | _ -> false)
check "reject port 99999" (match parseTarget "u@h:99999" with Error _ -> true | _ -> false)
check "default pin is RejectAll" (defaultConfig.HostKeyPin = RejectAll)

let sampleDigest = Array.init 32 (fun i -> byte (i * 7 + 3))
let fp = formatFingerprintSha256 sampleDigest
check "fingerprint starts with SHA256:" (fp.StartsWith("SHA256:"))
check "RejectAll denies host key" (not (verifyHostKeyPin RejectAll sampleDigest))
check "exact pin accepts host key" (verifyHostKeyPin (PinnedSha256 fp) sampleDigest)
let wrongDigest = Array.copy sampleDigest
wrongDigest.[0] <- wrongDigest.[0] ^^^ 1uy
check "mismatched pin rejects host key" (not (verifyHostKeyPin (PinnedSha256 fp) wrongDigest))

let ptyReq = encodePtyReqPayload 0u "xterm-256color" 80 24 640 384
check "pty-req starts with msg 98" (ptyReq.[0] = 98uy && ptyReq.[ptyReq.Length - 1] = 0uy)
let shellReq = encodeShellReqPayload 0u
check "shell req starts with msg 98" (shellReq.[0] = 98uy && shellReq.Length = 15)
let winChg = encodeWindowChangePayload 0u 100 30 800 480
check "window-change starts with msg 98" (winChg.[0] = 98uy && winChg.[22] = 0uy)

printfn "\n=== 6. Rbt.Term v0.2.0 Protocol Round-Trip ==="
check "ProtocolVersion.Min=2 Max=2" (ProtocolVersion.Min = 2 && ProtocolVersion.Max = 2)
let ch = ClientHello(ProtocolVersion.Min, ProtocolVersion.Max, [| Capabilities.Images |], "rbt-os-ssh-term", Nullable(0xD8DEE9), Nullable(0x1E222A), Nullable(8), Nullable(16))
let chJson = HandshakeJson.Serialize(ch)
let chParsed = HandshakeJson.ParseClientHello(chJson)
check "Rbt.Term ClientHello round-trip" (not (isNull chParsed) && chParsed.MinVersion = 2 && chParsed.MaxVersion = 2 && chParsed.Client = "rbt-os-ssh-term" && chParsed.CellW.Value = 8)
// Also confirm our lightweight encoder is accepted by Rbt.Term v0.2.0's real parser!
let compatParsed = HandshakeJson.ParseClientHello(helloJson)
check "ProtocolV2Framing hello accepted by Rbt.Term v0.2.0" (not (isNull compatParsed) && compatParsed.MinVersion = 2 && compatParsed.MaxVersion = 2 && compatParsed.Client = "rbt-os-ssh-term")
let sh = ServerHello(2, [| Capabilities.Images |], "rbt-term-srv")
let shJson = HandshakeJson.Serialize(sh)
let shParsed = HandshakeJson.ParseServerHello(shJson)
check "Rbt.Term ServerHello round-trip" (not (isNull shParsed) && shParsed.Version = 2 && shParsed.Server = "rbt-term-srv")
check "ProtocolV2Framing parses Rbt.Term ServerHello" (ProtocolV2Framing.tryParseServerHello shJson = Ok 2)

// Full Rbt.Term v0.2.0 TerminalDocument -> FrameEncoder.Keyframe -> ClientDocument.ApplyFrame round-trip
let srvDoc = TerminalDocument(40, 10)
let srvParser = VtParser(srvDoc)
srvParser.Feed(Encoding.UTF8.GetBytes("rbt-term v0.2.0\r\n\x1b]2;proto-v2-test\x07"))
let srvView = ClientView()
let writer = WireWriter()
let keyframe = FrameEncoder.Keyframe(srvDoc, srvView, writer)
let rbtDoc = ClientDocument()
rbtDoc.ApplyFrame(keyframe)
check "Rbt.Term v0.2.0 Keyframe -> ClientDocument cols/rows" (rbtDoc.Cols = 40 && rbtDoc.Rows = 10)
check "Rbt.Term v0.2.0 Keyframe -> ClientDocument title" (rbtDoc.Title = "proto-v2-test")
check "Rbt.Term v0.2.0 Keyframe non-empty payload" (keyframe.Length > 10)

printfn "\nResult: %d passed, %d failed" passed failed
if failed > 0 then exit 1
