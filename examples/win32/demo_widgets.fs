/// Widget gallery — a clone of Microsoft Control Spy's layout: a list box
/// sidebar selects which control demo is hosted in the main pane. The roster
/// of sections follows the Qt Widget Gallery (buttons, check boxes, radio
/// buttons, edit, list box, combo box, slider + progress bar).
///
/// Every section is wired the reactive way: control notifications set signals,
/// and effects update exactly the dependent controls (no section rebuilds —
/// all controls exist from startup and visibility is toggled per section).
[<AutoOpen>]
module DemoWidgets

// (section index, control hwnd) — visibility registry for section switching.
type SecList =
    | SecNil
    | SecCons of int * int * SecList

let mutable secCtrls = SecNil

let reg (sec: int) (h: int) : int =
    secCtrls <- SecCons (sec, h, secCtrls)
    h

// Section switch in three steps: hide everything, synchronously erase the
// freed background (a group box never repaints its interior, so revealing it
// over stale pixels would ghost), then show the new section on the clean slate.
let rec hideAllSec (lst: SecList) : unit =
    match lst with
    | SecNil -> ()
    | SecCons (_, h, rest) ->
        hideCtrl h
        hideAllSec rest

let rec showOnlySec (cur: int) (lst: SecList) : unit =
    match lst with
    | SecNil -> ()
    | SecCons (s, h, rest) ->
        (if s = cur then showCtrl h)
        showOnlySec cur rest

let showSec (cur: int) (lst: SecList) : unit =
    hideAllSec lst
    damageAll ()
    paintNow ()
    showOnlySec cur lst

let _ = createUIWindow "Widget Gallery - fsc Win32" 660 470 (rgb 240 240 240)

let header = addLabel "" 180 14 400 20
let desc = addLabel "" 180 36 460 36

let applyHeader (s: int) : unit =
    if s = 0 then
        setText header "Buttons"
        setText desc "Push buttons send BN_CLICKED through WM_COMMAND; a click bumps a signal and one effect repaints just the counter label."
    elif s = 1 then
        setText header "Check boxes"
        setText desc "Auto check boxes are non-exclusive. Each box feeds a signal; a memo sums them, so one toggle runs the count effect once."
    elif s = 2 then
        setText header "Radio buttons"
        setText desc "Auto radio buttons are exclusive within their WS_GROUP. The selection flows through a signal into the label."
    elif s = 3 then
        setText header "Edit"
        setText desc "The EDIT control reports every keystroke via EN_CHANGE; the handler mirrors the text and routes the length through a signal."
    elif s = 4 then
        setText header "List box"
        setText desc "LBN_SELCHANGE fires on selection; LB_GETTEXT reads the row back and updates only the label."
    elif s = 5 then
        setText header "Combo box"
        setText desc "A drop-down list (CBS_DROPDOWNLIST) reporting CBN_SELCHANGE."
    else
        setText header "Slider and progress"
        setText desc "The trackbar reports WM_HSCROLL; its position signal fans out to two effects - the progress bar and the value label."

// ---- section 0: buttons ----
let buildButtons () =
    let clicks = createSignal 0
    let _ = reg 0 (addLabel "Clicks:" 180 100 50 18)
    let v = reg 0 (addLabelR "0" 232 100 40 18)
    let _ = reg 0 (addButton "Click me" 180 130 100 28 (fun _ -> set clicks (get clicks + 1)))
    let _ = reg 0 (addButton "Reset" 290 130 80 28 (fun _ -> set clicks 0))
    let d = reg 0 (addButton "Disabled" 380 130 80 28 (fun _ -> ()))
    let _ = win32Call2 W32_EnableWindow d 0
    createEffect (fun () -> setInt v (get clicks))

// ---- section 1: check boxes (Qt group box example: non-exclusive group) ----
let buildChecks () =
    let c0 = createSignal 0
    let c1 = createSignal 0
    let c2 = createSignal 1
    let _ = reg 1 (addGroupBox "Pizza toppings" 180 95 200 120)
    let _ = reg 1 (addCheckbox "Cheese" 196 120 160 22 (fun self -> set c0 (isChecked self)))
    let _ = reg 1 (addCheckbox "Mushrooms" 196 148 160 22 (fun self -> set c1 (isChecked self)))
    let k2 = reg 1 (addCheckbox "Olives" 196 176 160 22 (fun self -> set c2 (isChecked self)))
    setChecked k2 1
    let total = createMemo (fun () -> get c0 + get c1 + get c2)
    let _ = reg 1 (addLabel "Checked:" 400 120 64 18)
    let v = reg 1 (addLabelR "1" 466 120 30 18)
    createEffect (fun () -> setInt v (get total))

// ---- section 2: radio buttons (exclusive group) ----
let buildRadios () =
    let sel = createSignal 0
    let _ = reg 2 (addGroupBox "Size" 180 95 160 120)
    let r0 = reg 2 (addRadio "Small" 196 120 120 22 true (fun _ -> set sel 0))
    let _ = reg 2 (addRadio "Medium" 196 148 120 22 false (fun _ -> set sel 1))
    let _ = reg 2 (addRadio "Large" 196 176 120 22 false (fun _ -> set sel 2))
    setChecked r0 1
    let _ = reg 2 (addLabel "Picked:" 360 120 56 18)
    let v = reg 2 (addLabel "Small" 418 120 90 18)
    createEffect (fun () ->
        let s = get sel
        if s = 0 then setText v "Small"
        elif s = 1 then setText v "Medium"
        else setText v "Large")

// ---- section 3: edit ----
let buildEdit () =
    let len = createSignal 5
    let _ = reg 3 (addLabel "Mirror:" 180 170 50 18)
    let mirror = reg 3 (addLabel "Hello" 232 170 260 18)
    let e = reg 3 (addEdit "Hello" 180 120 220 24 (fun self ->
        let buf = win32Scratch () + 832
        let n = win32Call3 W32_GetWindowTextA self buf 60
        setTextPtr mirror buf
        set len n))
    let _ = e
    let _ = reg 3 (addLabel "Length:" 420 124 54 18)
    let v = reg 3 (addLabelR "5" 476 124 30 18)
    createEffect (fun () -> setInt v (get len))

// ---- section 4: list box ----
let buildList () =
    let _ = reg 4 (addLabel "Selected:" 360 124 64 18)
    let v = reg 4 (addLabel "(none)" 360 146 130 18)
    let lb = addListbox 180 120 150 140 (fun self ->
        let buf = win32Scratch () + 704
        lbText self (lbSel self) buf
        setTextPtr v buf)
    let _ = reg 4 lb
    lbAdd lb "Apple"
    lbAdd lb "Banana"
    lbAdd lb "Cherry"
    lbAdd lb "Date"
    lbAdd lb "Elderberry"

// ---- section 5: combo box ----
let buildCombo () =
    let _ = reg 5 (addLabel "Selected:" 360 124 64 18)
    let v = reg 5 (addLabel "Spring" 360 146 130 18)
    let cb = addCombo 180 120 150 200 (fun self ->
        let buf = win32Scratch () + 704
        cbText self (cbSel self) buf
        setTextPtr v buf)
    let _ = reg 5 cb
    cbAdd cb "Spring"
    cbAdd cb "Summer"
    cbAdd cb "Autumn"
    cbAdd cb "Winter"
    cbSetSel cb 0

// ---- section 6: slider + progress ----
let buildSlider () =
    let v = createSignal 30
    let tb = reg 6 (addTrackbar 180 120 260 30 (fun self -> set v (trackPos self)))
    let pb = reg 6 (addProgress 180 162 260 18)
    let _ = reg 6 (addLabel "Value:" 460 126 46 18)
    let vl = reg 6 (addLabelR "30" 508 126 36 18)
    setTrack tb 30
    createEffect (fun () -> setProgress pb (get v))
    createEffect (fun () -> setInt vl (get v))

buildButtons ()
buildChecks ()
buildRadios ()
buildEdit ()
buildList ()
buildCombo ()
buildSlider ()

// ---- sidebar (Control Spy style): pick the hosted demo ----
let section = createSignal 0

let sidebar = addListbox 10 10 150 390 (fun self -> set section (lbSel self))
let _ =
    lbAdd sidebar "Buttons"
    lbAdd sidebar "Check boxes"
    lbAdd sidebar "Radio buttons"
    lbAdd sidebar "Edit"
    lbAdd sidebar "List box"
    lbAdd sidebar "Combo box"
    lbAdd sidebar "Slider + progress"
    lbSetSel sidebar 0

createEffect (fun () ->
    let s = get section
    applyHeader s
    showSec s secCtrls)

runUI ()
