module Program

open System
open System.Diagnostics
open System.Net.Sockets
open System.Security.Authentication
open Fixtures
open ProviderTests

/// Run the PE consumer against winhttp.dll. host.c sends each RbtResourceCall here over a
/// socket, and this applies the rules of NtResources.dispatch before the provider sees it.
let consumer (host: string) (dll: string) (exe: string) (scenario: string) (server: Server) (l: Launch) =
    let path = IO.Path.Combine(IO.Path.GetDirectoryName exe, "broker.sock")
    IO.File.Delete path
    use listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
    listener.Bind(UnixDomainSocketEndPoint path)
    listener.Listen 1
    let info = ProcessStartInfo(host, [ dll; exe; path; scenario; string server.Port ])
    use child = Process.Start info
    use _ = { new IDisposable with member _.Dispose() = try child.Kill() with _ -> () }
    let accepting = listener.AcceptAsync()
    if not (accepting.Wait 10000) then failwithf "%s: the host did not connect" scenario
    use stream = new NetworkStream(accepting.Result, true)
    let head = Array.zeroCreate<byte> 24
    let page = Array.zeroCreate<byte> 4096
    let mutable calls = 0
    let mutable reads = 0
    let mutable live = true
    while live do
        if stream.ReadAtLeast(Span<byte>(head), 24, false) < 24 then live <- false
        else
            calls <- calls + 1
            let service, op, length = BitConverter.ToInt64(head, 0), BitConverter.ToInt64(head, 8), BitConverter.ToInt64(head, 16)
            Array.Clear page
            let result =
                if length < 0L || length > 4096L then -22L
                else
                    stream.ReadExactly(page, 0, int length)
                    if service <> 5L then -1L
                    else
                        if op = WebGrant.opRead then reads <- reads + 1
                        if scenario = "revoked" && reads = 4 then WebGrant.revoke l.Web
                        let result = WebGrant.call l.Web op page length
                        if result > length then -5L else result
            stream.Write(BitConverter.GetBytes result, 0, 8)
            if result > 0L then stream.Write(page, 0, int result)
    child.WaitForExit()
    equal (scenario + " exit status") child.ExitCode 0
    equal (scenario + " connections left") l.Link.Open 0
    check (scenario + " used the provider") (calls > 0)
    WebGrant.revoke l.Web
    printfn "PASS: PE consumer, %s (%d provider calls)" scenario calls

[<EntryPoint>]
let main args =
    let root, otherRoot = newRoot "Root", newRoot "Other root"
    let certificate = newLeaf root "localhost" -1.0 1.0
    let plain = (Server None).Start()
    let secure = (Server(Some { Certificate = certificate; Protocols = SslProtocols.Tls12 ||| SslProtocols.Tls13 })).Start()
    let trust = Some(trustIn [ root ])
    let stage name (run: unit -> unit) =
        let before = checks
        run ()
        printfn "PASS: %s (%d checks)" name (checks - before)
    stage "origins" refusedConfigurations
    stage "redirect targets" redirects
    stage "http" (fun () -> transfers false plain None)
    stage "https" (fun () -> transfers true secure trust)
    stage "response heads" (fun () -> head plain)
    stage "hostile client" (fun () -> authority plain ((Server None).Start()))
    stage "TLS policy" (fun () -> tls secure root otherRoot certificate)
    stage "revocation" (fun () -> revocation secure plain root)
    if args.Length = 3 then
        let run scenario server l = consumer args.[0] args.[1] args.[2] scenario server l
        plain.Clear()
        run "http" plain (launch false "localhost" plain.Port None)
        check "escaped target" (plain.Requests |> List.exists (fun r -> r.Head.StartsWith "GET /a%20b%C3%A9%F0%9F%98%80%?x%20y HTTP/1.1\r\n"))
        secure.Clear()
        run "https" secure (launch true "localhost" secure.Port trust)
        secure.Clear()
        run "insecure" secure (launch true "localhost" secure.Port (Some(trustIn [ otherRoot ])))
        run "misnamed" secure (launch true "localhost.example" secure.Port trust)
        equal "refused servers got no request" secure.Requests []
        run "revoked" plain (launch false "localhost" plain.Port None)
    else printfn "NOT RUN: PE consumer (usage: Tests HOST WINHTTP.dll CONSUMER.exe)"
    0
