// SVG paths arrive as text, including rounded overflow clips and CSS masks.
// Parse straight into Raster's absolute segments, without a CLR float parser.
module WebPaintPath

open Rbt.Renderer

let radians degrees = degrees * (System.Math.PI / 180.0)

let parse (text: string) =
    let mutable i = 0
    let mutable valid = true
    let peek () = if i < text.Length then text.[i] else '\000'
    let take c =
        if peek () <> c then false
        else i <- i+1; true
    let spaces () =
        while take ' ' || take ',' || take '\t' || take '\n' || take '\r' do ()
    let digit () = peek () >= '0' && peek () <= '9'
    let sign () =
        if take '-' then -1.0
        else take '+' |> ignore; 1.0
    let number () =
        spaces ()
        let direction = sign ()
        let mutable digits = 0
        let mutable value = 0.0
        let read () =
            while digit () do
                value <- value * 10.0 + float (int text.[i] - 48)
                i <- i+1
                digits <- digits+1
        read ()
        let whole = digits
        if take '.' then read ()
        if digits = 0 || digits > 64 then valid <- false
        let mutable exponent = whole - digits
        if take 'e' || take 'E' then
            let dir = int (sign ())
            if not (digit ()) then valid <- false
            let mutable power = 0
            while digit () do
                power <- min 400 (power * 10 + int text.[i] - 48)
                i <- i+1
            exponent <- exponent + dir * power
        while exponent < 0 do
            value <- value / 10.0
            exponent <- exponent + 1
        while exponent > 0 do
            value <- value * 10.0
            exponent <- exponent - 1
        if value > 1048576.0 then valid <- false
        direction * value
    let flag () =
        spaces ()
        if take '1' then true
        else
            if not (take '0') then valid <- false
            false
    let mutable current = vec2 0.0 0.0
    let mutable origin = current
    let mutable control = current
    let mutable previous = ' '
    let mutable cmd = ' '
    let mutable relative = false
    let point () =
        let p = vec2 (number ()) (number ())
        if relative then { X = current.X + p.X; Y = current.Y + p.Y } else p
    let reflect () = { X = current.X * 2.0 - control.X; Y = current.Y * 2.0 - control.Y }
    let mutable path = []
    let mutable count = 0
    let add seg (p: Vec2) =
        if abs p.X > 1048576.0<px> || abs p.Y > 1048576.0<px> then valid <- false
        path <- seg :: path
        current <- p
        count <- count + 1
        if count > 8192 then valid <- false
    spaces ()
    while valid && i < text.Length do
        let ch = text.[i]
        if (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') then
            relative <- ch >= 'a'
            cmd <- if relative then char (int ch - 32) else ch
            i <- i+1
        if count = 0 && cmd <> 'M' then valid <- false
        let start = i
        match cmd with
        | 'M' ->
            origin <- point ()
            add (MoveTo origin) origin
            cmd <- 'L'
        | 'L' | 'H' | 'V' ->
            let p =
                if cmd = 'H' then
                    let x = number () * 1.0<px>
                    { current with X = if relative then x + current.X else x }
                elif cmd = 'V' then
                    let y = number () * 1.0<px>
                    { current with Y = if relative then y + current.Y else y }
                else point ()
            add (LineTo p) p
        | 'C' | 'S' ->
            let a =
                if cmd = 'C' then point ()
                elif previous = 'C' || previous = 'S' then reflect ()
                else current
            control <- point ()
            let p = point ()
            add (CubicTo(a, control, p)) p
        | 'Q' | 'T' ->
            control <-
                if cmd = 'Q' then point ()
                elif previous = 'Q' || previous = 'T' then reflect ()
                else current
            let p = point ()
            add (QuadTo(control, p)) p
        | 'A' ->
            let rx = number () * 1.0<px>
            let ry = number () * 1.0<px>
            let angle = radians (number ())
            let large = flag ()
            let sweep = flag ()
            let p = point ()
            add (ArcTo(rx, ry, angle, large, sweep, p)) p
        | 'Z' ->
            add Close origin
            cmd <- ' '
        | _ -> valid <- false
        previous <- cmd
        if i = start && cmd <> ' ' then valid <- false
        spaces ()
    if valid then Some (List.rev path) else None
