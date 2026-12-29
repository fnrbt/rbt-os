module ConfigTests

let ascii (s: string) = Array.map byte (s.ToCharArray())
let mutable count = 0
let mutable failed = 0

let check name ok =
    count <- count + 1
    if not ok then
        failed <- failed + 1
        printfn "FAIL %s" name

let accept (data: byte[]) secure host port ip roots =
    let expected: WebConfig.Config = { Secure = secure; Host = host; Port = port; Ip = ip; Roots = roots }
    check (sprintf "accept %s:%d" host port) (WebConfig.parse data = Some expected)

let rejectBytes name data = check ("reject " + name) (WebConfig.parse data = None)
let reject (s: string) = rejectBytes (sprintf "%A" s) (ascii s)

let label n = String.replicate n "a"
let http = "http://localhost:80@127.0.0.1"
let https = ascii "https://localhost:443@127.0.0.1\n"

[<EntryPoint>]
let main _ =
    accept (ascii http) false "localhost" 80 0x7F000001u [||]
    accept (ascii "http://WWW.Ex-4mple.COM:65535@223.255.0.9") false "www.ex-4mple.com" 65535 0xDFFF0009u [||]
    accept (ascii "http://1.2.a:1@1.2.3.4") false "1.2.a" 1 0x01020304u [||]
    accept (ascii ("http://" + label 63 + ":1@1.2.3.4")) false (label 63) 1 0x01020304u [||]
    let longest = String.concat "." [ label 63; label 63; label 63; label 61 ]
    accept (ascii ("http://" + longest + ":1@1.2.3.4")) false longest 1 0x01020304u [||]
    // The root is opaque: LF, NUL, ':' and '@' in it are data.
    let root = [| 0x30uy; 10uy; 0uy; 58uy; 64uy; 255uy; 10uy |]
    accept (Array.append https root) true "localhost" 443 0x7F000001u [| root |]
    let largest = Array.create (WebConfig.maxConfig - https.Length) 0x30uy
    accept (Array.append https largest) true "localhost" 443 0x7F000001u [| largest |]
    rejectBytes "over cap" (Array.concat [ https; largest; [| 0uy |] ])

    // Every truncation inside the line, and a missing LF or root.
    for n = 0 to http.Length - 1 do
        reject (http.Substring(0, n))
    for n = 0 to https.Length do
        rejectBytes (sprintf "https prefix %d" n) (Array.sub https 0 n)
    // Any byte after an http line, and any non-ASCII byte in a host.
    for b = 0 to 255 do
        if b < 48 || b > 57 then rejectBytes (sprintf "http trailing %d" b) (Array.append (ascii http) [| byte b |])
        if b >= 128 then rejectBytes (sprintf "host byte %d" b) (Array.concat [ ascii "http://a"; [| byte b |]; ascii "b:80@1.2.3.4" ])
    rejectBytes "CRLF" (Array.append (ascii "https://localhost:443@127.0.0.1\r\n") root)

    for scheme in [ ""; "HTTP://"; "Http://"; "ftp://"; "http:/"; "http:///"; " http://"; "\uFEFFhttp://" ] do
        reject (scheme + "localhost:80@127.0.0.1")
    for host in [ ""; "."; "a."; ".a"; "a..b"; "-a"; "a-"; "a-.b"; "a.-b"; "a_b"; "a b"; "*.a"; "a/b"; "u@a"; "[::1]"; "a%62"
                  "127.0.0.1"; "127.1"; "2130706433"; "0x7f000001"; "a\000b"; "a\nb"; label 64; longest + "a" ] do
        reject ("http://" + host + ":80@127.0.0.1")
    for port in [ ""; "0"; "080"; "65536"; "99999"; "100000"; "4294967376"; "+80"; "-1"; " 80"; "80 "; "8x"; "80:80"; "80/" ] do
        reject ("http://localhost:" + port + "@127.0.0.1")
    for ip in [ ""; "1"; "1.2.3"; "1.2.3."; ".1.2.3"; "1..2.3"; "1.2.3.4."; "1.2.3.4.5"; "256.1.1.1"; "1.1.1.256"; "01.2.3.4"
                "1.2.3.00"; "1.2.3.-4"; "1.2.3.x"; "0x1.2.3.4"; " 1.2.3.4"; "1.2.3.4 "; "1.2.3.4:80"; "1.2.3.4/"; "1.2.3.4@1.2.3.4"
                "::1"; "a.b"; "0.0.0.0"; "0.1.2.3"; "224.0.0.1"; "255.255.255.255" ] do
        reject ("http://localhost:80@" + ip)
    reject "http://localhost@127.0.0.1"
    reject "http://localhost:80"
    printfn "WebConfig: %d checks, %d failed" count failed
    if failed = 0 then 0 else 1
