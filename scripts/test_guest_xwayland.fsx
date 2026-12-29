// Real guest processes over the shim's Unix loopback transport. Run via
// scripts/test_guest_xwayland.sh; no desktop compositor or VM required.
#load "../lib/wayland/wire.fs"
#load "../lib/wayland/wayland.fs"
#load "../services/virtualization/hv_vsock.fs"
#load "../services/virtualization/hv_wayland.fs"

open System
open System.Net.Sockets
open System.IO
open HvWayland

let runtime = Environment.GetEnvironmentVariable "XDG_RUNTIME_DIR"
let run () =
    use listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
    listener.Bind(UnixDomainSocketEndPoint(Path.Combine(runtime, "host")))
    listener.Listen 1
    use conn = listener.Accept()
    conn.ReceiveTimeout <- 5000
    use stream = new NetworkStream(conn)
    let server = createDefaultServer { Label = "Linux guest"; AccentRgb = 0x3A82F6u; ForceSsd = true }
    let buf = Array.zeroCreate<byte> 65536
    let mutable mapped = false
    while not mapped do
        let n = stream.Read(buf, 0, buf.Length)
        if n = 0 then failwith "guest disconnected before mapping the X11 window"
        match feedRwl1Bytes server buf 0 n with
        | Error reason -> failwithf "RWL1: %s" reason
        | Ok () -> ()
        for bytes in drainOutFrames server do
            stream.Write(bytes, 0, bytes.Length)
        for frame in Wayland.drainCommittedFrames server.Protocol do
            printfn "RWL1: %s %dx%d" frame.Title frame.Width frame.Height
            if frame.Title = "rbt-X11" && frame.Width > 0 && frame.Height > 0 then
                let start = frame.Offset
                let last = start + (frame.Height - 1) * frame.Stride + 4 * frame.Width
                mapped <- frame.Pixels.[start..last-1] |> Array.exists ((<>) 0uy)
    File.WriteAllText(Path.Combine(runtime, "mapped"), "ok")
    // Keep the client connected until the session launcher has shut down.
    while stream.Read(buf, 0, buf.Length) > 0 do ()

run ()
