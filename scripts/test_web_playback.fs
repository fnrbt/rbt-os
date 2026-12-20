module PlaybackChecks

open WebPlayback

// rbtc --run --entry main user/browser/WebPlayback.fs scripts/test_web_playback.fs
let main () =
    let mutable written = 0L
    // Matroska millisecond timestamps for ten seconds of continuous 48 kHz
    // AAC. Rounding each packet independently would insert/drop samples.
    for i = 0 to 469 do
        let pts = ((int64 i * 1024L + 24L) / 48L) * 1000L
        written <- packetStart written pts + 1024L
    let struct (w, h, step) = scale 1920 1080 131072
    let struct (tall, narrow, _) = scale 1 65535 4096
    if written <> 470L * 1024L then 1
    elif packetStart written (micros written + 100000L) <> written + 4800L then 2
    elif packetStart written (micros written - 20000L) <> written - 960L then 3
    elif frames (micros 9876543210L) <> 9876543210L then 4
    elif sampleLeft (stereo -42000 40000) <> -32768 || sampleRight (stereo -42000 40000) <> 32767 then 5
    elif sampleLeft (stereo 1234 -32123) <> 1234 || sampleRight (stereo 1234 -32123) <> -32123 then 6
    elif premultiply 0x80FF8040u <> 0x80804020u || premultiply 0x00123456u <> 0u then 7
    elif w <> 480 || h <> 270 || step <> 4 || tall <> 1 || narrow <> 4096 then 8
    else 42
