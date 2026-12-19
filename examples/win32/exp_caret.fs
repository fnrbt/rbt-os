/// Experiment 5 — format as you type without losing the caret. The UI's
/// self-write guard drops the formatter's own EN_CHANGE echo. Keep the
/// caret's distance from the end when replacing text. Typing 1234567 should
/// yield 1,234,567; pressing Home and then typing 98 should yield 981,234,567.
[<AutoOpen>]
module ExpCaret

open System
open System.Buffers

let private groupDigits (text: string) =
    let mutable digits = 0
    for c in text do
        if Char.IsAsciiDigit c then
            digits <- digits + 1

    if digits = 0 then ""
    elif digits <= 3 && digits = text.Length then text
    else
        let length = digits + (digits - 1) / 3
        String.Create(length, text, SpanAction<char, string>(fun output source ->
            let mutable position = output.Length
            let mutable group = 0
            for i = source.Length - 1 downto 0 do
                let c = source[i]
                if Char.IsAsciiDigit c then
                    if group = 3 then
                        position <- position - 1
                        output[position] <- ','
                        group <- 0
                    position <- position - 1
                    output[position] <- c
                    group <- group + 1))

let run () =
    createUIWindow "Caret Experiment" 420 120 (rgb 240 240 240) |> ignore
    addLabel "Type digits; they group with commas as you type:" 20 12 380 18 |> ignore

    addEdit "" 20 36 200 24 (fun self ->
        let text = getText self
        let formatted = groupDigits text
        if formatted <> text then
            let fromEnd = text.Length - editCaret self
            setText self formatted
            editSetCaret self (max 0 (formatted.Length - fromEnd))) |> ignore

    runUI ()
