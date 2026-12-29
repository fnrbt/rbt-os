module DesktopHost

open Rbt.Renderer
open Composit.Shell
module Window = Composit.Desktop.Window
module Decor = Composit.WindowDecorations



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

// focus is a showcase sample, 0..255. The endpoint rasters and header of such a
// style do not depend on which window is active, so a focus change keeps the
// node's caches. Classic styles rasterize the active state and ignore the sample.
let node chrome sid title active focus marking x y w h =
    let theme = Theme.defaultDecorationTheme ()
    let sampled = Theme.isShowcase theme
    match chrome.Nodes.[sid] with
    | Some cached when (sampled || cached.IsActive = active) && cached.Title = title && cached.Marking = marking && cached.Theme.Name = theme.Name &&
                       cached.Geometry.ClientWidth = w && cached.Geometry.ClientHeight = h ->
        if cached.IsActive = active && (not sampled || cached.Focus = focus) &&
           cached.Geometry.ClientX = x && cached.Geometry.ClientY = y then cached
        else
            let current = if cached.IsActive = active then cached else { cached with Window.IsActive = active }
            let updated = Window.move (Window.withFocus focus current) x y
            chrome.Nodes.[sid] <- Some updated
            updated
    | _ ->
        let created =
            Window.createMarked chrome.Resources theme title active marking x y w h
            |> Window.withFocus focus
        chrome.Nodes.[sid] <- Some created
        created

