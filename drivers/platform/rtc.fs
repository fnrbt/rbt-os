module Rtc

// Sample the RTC once in the boot composer. Desktops inherit a time offset,
// never a port that could reprogram the machine's wake alarm.
let bootClock (cmos: IoPort) =
    let read i =
        ioWr8 cmos 0<regoff> i
        ioRd8 cmos 1<regoff>
    let mutable epoch = 0L
    let limit = deadlineInMs 20L<ms>
    while epoch = 0L && not (deadlinePassed limit) do
        if read 10 &&& 128 = 0 then
            let mode = read 11
            let decode n = if mode &&& 4 <> 0 then n else (n >>> 4) * 10 + (n &&& 15)
            let sec = read 0
            let minute = decode (read 2)
            let rawHour = read 4
            let hour = decode (rawHour &&& 127)
            let hour24 = if mode &&& 2 <> 0 then hour else hour % 12 + (rawHour >>> 7) * 12
            let day = decode (read 7)
            let month = decode (read 8)
            let year = 2000 + decode (read 9)
            if read 10 &&& 128 = 0 && read 0 = sec && month >= 1 && month <= 12 && day >= 1 && day <= 31 then
                let y = if month <= 2 then year - 1 else year
                let m = if month <= 2 then month + 9 else month - 3
                let days = y * 365 + y / 4 - y / 100 + y / 400 + (153 * m + 2) / 5 + day - 719469
                epoch <- int64 days * 86400000L + int64 (hour24 * 3600 + minute * 60 + decode sec) * 1000L
    epoch - int64 (nowMs ())
