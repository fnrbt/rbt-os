/// Model flags (QEMU `args=` string, split on whitespace).
namespace FakeUsb

open System

type Transport =
    | Iso
    | Bulk

type CamOptions =
    { /// c270 (external Logitech C270) | b751 (ThinkPad X1 Carbon Gen 10 integrated RGB+IR)
      /// | dock-audio (ThinkPad USB-C Dock Gen2 USB Audio, UAC2 headset jack; Uac2.fs)
      Profile: string
      Transport: Transport
      /// include DHT in MJPEG frames (default: omitted, like the reference cameras)
      JpegDht: bool
      JpegQuality: int
      /// time from stream start (alt > 0 / commit) to the first frame
      StartupNs: int64
      /// physical privacy shutter closed at power-on (b751)
      ShutterClosed: bool
      /// raw YUYV/GREY frames from a host file instead of the test pattern (frames
      /// of exactly the negotiated size, read in a loop)
      SourceFile: string option
      Verbose: bool
      /// log every control request
      TraceCtrl: bool
      /// UAC2 dock audio: what is in the combo jack at power-on
      /// (headset = TRRS headphones + mic | headphone | none)
      Jack: string }

module CamOptions =
    let defaults =
        { Profile = "c270"; Transport = Iso; JpegDht = false; JpegQuality = 85
          StartupNs = 66_000_000L; ShutterClosed = false; SourceFile = None
          Verbose = false; TraceCtrl = false; Jack = "headset" }

    let parse (argv: string[]) =
        let mutable o = defaults
        let mutable i = 0
        let next () =
            i <- i + 1
            if i >= argv.Length then failwith ("missing value after " + argv.[i - 1])
            argv.[i]
        while i < argv.Length do
            match argv.[i] with
            | "--profile" -> o <- { o with Profile = (next ()).ToLowerInvariant() }
            | "--transport" ->
                o <- { o with Transport = (match next () with
                                           | "bulk" -> Bulk
                                           | "iso" -> Iso
                                           | v -> failwith ("--transport iso|bulk, not " + v)) }
            | "--jpeg-dht" -> o <- { o with JpegDht = true }
            | "--jpeg-quality" -> o <- { o with JpegQuality = int (next ()) }
            | "--startup-ms" -> o <- { o with StartupNs = int64 (next ()) * 1_000_000L }
            | "--shutter-closed" -> o <- { o with ShutterClosed = true }
            | "--source" -> o <- { o with SourceFile = Some(next ()) }
            | "--verbose" -> o <- { o with Verbose = true }
            | "--trace-ctrl" -> o <- { o with TraceCtrl = true }
            | "--jack" ->
                o <- { o with Jack = (match next () with
                                      | "headset" | "headphone" | "none" as j -> j
                                      | v -> failwith ("--jack headset|headphone|none, not " + v)) }
            | a -> failwith ("unknown model flag " + a)
            i <- i + 1
        o
