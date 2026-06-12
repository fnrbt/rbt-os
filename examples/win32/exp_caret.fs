/// Experiment 5 — format-as-you-type with caret preservation.
/// The EDIT's own EN_CHANGE handler rewrites the SAME control (thousands
/// separators), which is only sane because of the selfWrite guard: the
/// rewrite's echo is dropped, so the formatter runs once per user keystroke,
/// not recursively. SetWindowText resets the caret to 0, so the handler
/// restores it preserving the caret's distance from the END of the text
/// (stable under commas being inserted to its left).
///
/// Verification is logical, not visual: if the caret were lost after each
/// rewrite, subsequent keystrokes would land at position 0 and scramble the
/// number. Typing 1234567 must yield "1,234,567"; then Home + 98 must yield
/// "981,234,567" (insertion at the preserved caret, then regrouping).
[<AutoOpen>]
module ExpCaret

let _ = createUIWindow "Caret Experiment" 420 120 (rgb 240 240 240)
let _ = addLabel "Type digits; they group with commas as you type:" 20 12 380 18

let _ = addEdit "" 20 36 200 24 (fun self ->
    let buf = win32Scratch () + 832
    let n = win32Call3 W32_GetWindowTextA self buf 40
    let fromEnd = n - editCaret self
    // keep only digits
    let dig = win32Scratch () + 880
    let mutable i = 0
    let mutable d = 0
    while i < n do
        let ch = ptrRead8 (buf + i)
        if ch >= 48 && ch <= 57 then
            ptrWrite8 (dig + d) ch
            d <- d + 1
        i <- i + 1
    // regroup with commas every 3 from the right
    let out = win32Scratch () + 928
    let mutable o = 0
    let mutable j = 0
    while j < d do
        if j > 0 && (d - j) % 3 = 0 then
            ptrWrite8 (out + o) 44
            o <- o + 1
        ptrWrite8 (out + o) (ptrRead8 (dig + j))
        o <- o + 1
        j <- j + 1
    ptrWrite8 (out + o) 0
    setTextPtr self out                      // guarded: echo dropped, no re-entry
    let np = o - fromEnd
    editSetCaret self (if np < 0 then 0 else np))

runUI ()
