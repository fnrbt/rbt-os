module WindowPolicy

/// Distance from the client to the frame's actual outer edges: left, top, and
/// the shared right and bottom. wm2 has only a hairline on the trailing sides;
/// its BorderWidth is that of the top and left strips.
let themeInsets (theme: Composit.Shell.Theme.Theme) =
    let left, top = Composit.WindowDecorations.clientOffsetForTheme theme
    let trailing = if theme.TabStyle = Composit.Shell.Theme.Wm2 then 1 else theme.BorderWidth
    struct (left, top, trailing)

let frameInsets () = themeInsets (Composit.Shell.Theme.defaultDecorationTheme ())

/// Client work area. An opted-in desktop measures to the actual frame edge. A
/// classic session keeps a full BorderWidth free, which only differs for wm2.
let contentLimits width height inset optedIn flags =
    if flags &&& COMP_F_DECORATED = 0 then struct (0, 0, width, height)
    else
        let struct (left, title, trailing) = frameInsets ()
        let border =
            if optedIn then trailing
            else (Composit.Shell.Theme.defaultDecorationTheme ()).BorderWidth
        let top = title + inset
        struct (left, top, width - left - border, height - top - border)
