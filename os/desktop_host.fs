module DesktopHost

open Rbt.Renderer
open Composit.Shell
module Window = Composit.Desktop.Window
module Decor = Composit.WindowDecorations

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


type UiFonts =
    { Regular: Text.FontData
      Bold: Text.FontData
      Wm2Title: Text.FontData option
      Menu: Text.FontData option }

type Chrome =
    { Resources: Decor.DecorationResources
      Nodes: Window.Node option[] }

let chrome capacity =
    let regular = NotoSans.regular ()
    let bold = NotoSans.bold ()
    { Resources = Decor.createResources regular bold; Nodes = Array.create capacity None }

let chromeWithFonts capacity (fonts: UiFonts) =
    let baseRes = Decor.createResources fonts.Regular fonts.Bold
    let res =
        match fonts.Wm2Title with
        | Some luc ->
            { baseRes with
                Wm2TitleFont = fun () ->
                    Some { Decor.Fonts = [ luc; fonts.Bold; fonts.Regular ]; Decor.FontSize = Text.unitsPerEm luc } }
        | None -> baseRes
    { Resources = res; Nodes = Array.create capacity None }

let node chrome sid title active x y w h =
    let theme = Theme.currentUiTheme ()
    match chrome.Nodes.[sid] with
    | Some cached when cached.IsActive = active && cached.Title = title && cached.Theme.Name = theme.Name &&
                       cached.Geometry.ClientWidth = w && cached.Geometry.ClientHeight = h ->
        let moved = Window.move cached x y
        chrome.Nodes.[sid] <- Some moved
        moved
    | _ ->
        let created = Window.create chrome.Resources theme title active x y w h
        chrome.Nodes.[sid] <- Some created
        created

