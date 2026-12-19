/// A Control Spy-style gallery of native controls. Notifications feed signals,
/// and effects update the dependent controls without rebuilding any section.
[<AutoOpen>]
module DemoWidgets

let run () =
    let sections = [|
        "Buttons", "Buttons send BN_CLICKED through WM_COMMAND; a click bumps a signal, and an effect updates the counter."
        "Check boxes", "Independent check boxes feed signals. A memo sums them so one toggle updates the count once."
        "Radio buttons", "Auto radio buttons are exclusive within their WS_GROUP. A signal carries the selection to the label."
        "Edit", "The EDIT control reports each keystroke with EN_CHANGE. The handler mirrors the text and signals its length."
        "List box", "LBN_SELCHANGE reports a selection. LB_GETTEXT reads that row back into the label."
        "Combo box", "A drop-down list (CBS_DROPDOWNLIST) reports CBN_SELCHANGE."
        "Slider and progress", "The trackbar reports WM_HSCROLL. A position signal drives both the progress bar and the value label."
    |]
    let controls = Array.init sections.Length (fun _ -> ResizeArray<nativeint>())
    let register section hwnd =
        controls[section].Add hwnd
        hwnd

    createUIWindow "Win32 Widget Gallery - F#/.NET" 660 470 (rgb 240 240 240) |> ignore

    let header = addLabel "" 180 14 400 20
    let description = addLabel "" 180 36 460 36

    let label section text x y w h = register section (addLabel text x y w h)
    let counter section text x y w h = register section (addLabelR text x y w h)

    let buildButtons () =
        let reg hwnd = register 0 hwnd
        let clicks = createSignal 0
        label 0 "Clicks:" 180 100 50 18 |> ignore
        let value = counter 0 "0" 232 100 40 18
        reg (addButton "Click me" 180 130 100 28 (fun _ -> set clicks (get clicks + 1))) |> ignore
        reg (addButton "Reset" 290 130 80 28 (fun _ -> set clicks 0)) |> ignore
        let disabled = reg (addButton "Disabled" 380 130 80 28 ignore)
        W32_EnableWindow disabled 0 |> ignore
        createEffect (fun () -> setInt value (get clicks)) |> ignore

    let buildChecks () =
        let reg hwnd = register 1 hwnd
        let cheese = createSignal 0
        let mushrooms = createSignal 0
        let olives = createSignal 1
        reg (addGroupBox "Pizza toppings" 180 95 200 120) |> ignore
        reg (addCheckbox "Cheese" 196 120 160 22 (fun self -> set cheese (isChecked self))) |> ignore
        reg (addCheckbox "Mushrooms" 196 148 160 22 (fun self -> set mushrooms (isChecked self))) |> ignore
        let last = reg (addCheckbox "Olives" 196 176 160 22 (fun self -> set olives (isChecked self)))
        setChecked last 1
        let total = createMemo (fun () -> get cheese + get mushrooms + get olives)
        label 1 "Checked:" 400 120 64 18 |> ignore
        let value = counter 1 "1" 466 120 30 18
        createEffect (fun () -> setInt value (get total)) |> ignore

    let buildRadios () =
        let reg hwnd = register 2 hwnd
        let selection = createSignal 0
        reg (addGroupBox "Size" 180 95 160 120) |> ignore
        let sizes = [| "Small"; "Medium"; "Large" |]
        for i = 0 to sizes.Length - 1 do
            let first = i = 0
            let radio = reg (addRadio sizes[i] 196 (120 + i * 28) 120 22 first (fun _ -> set selection i))
            if first then setChecked radio 1
        label 2 "Picked:" 360 120 56 18 |> ignore
        let value = label 2 "Small" 418 120 90 18
        createEffect (fun () -> setText value sizes[get selection]) |> ignore

    let buildEdit () =
        let length = createSignal 5
        label 3 "Mirror:" 180 170 50 18 |> ignore
        let mirror = label 3 "Hello" 232 170 260 18
        register 3 (addEdit "Hello" 180 120 220 24 (fun self ->
            let text = getText self
            setText mirror text
            set length text.Length))
        |> ignore
        label 3 "Length:" 420 124 54 18 |> ignore
        let value = counter 3 "5" 476 124 30 18
        createEffect (fun () -> setInt value (get length)) |> ignore

    let buildList () =
        label 4 "Selected:" 360 124 64 18 |> ignore
        let value = label 4 "(none)" 360 146 130 18
        let list = register 4 (addListbox 180 120 150 140 (fun self ->
            let selected = lbSel self
            setText value (if selected < 0 then "(none)" else lbItemText self selected)))
        for fruit in ["Apple"; "Banana"; "Cherry"; "Date"; "Elderberry"] do
            lbAdd list fruit

    let buildCombo () =
        label 5 "Selected:" 360 124 64 18 |> ignore
        let value = label 5 "Spring" 360 146 130 18
        let combo = register 5 (addCombo 180 120 150 200 (fun self ->
            let selected = cbSel self
            setText value (if selected < 0 then "(none)" else cbItemText self selected)))
        for season in ["Spring"; "Summer"; "Autumn"; "Winter"] do
            cbAdd combo season
        cbSetSel combo 0

    let buildSlider () =
        let value = createSignal 30
        let trackbar = register 6 (addTrackbar 180 120 260 30 (fun self -> set value (trackPos self)))
        let progress = register 6 (addProgress 180 162 260 18)
        label 6 "Value:" 460 126 46 18 |> ignore
        let output = counter 6 "30" 508 126 36 18
        setTrack trackbar 30
        createEffect (fun () -> setProgress progress (get value)) |> ignore
        createEffect (fun () -> setInt output (get value)) |> ignore

    buildButtons ()
    buildChecks ()
    buildRadios ()
    buildEdit ()
    buildList ()
    buildCombo ()
    buildSlider ()

    let section = createSignal 0
    let sidebar = addListbox 10 10 150 390 (fun self ->
        let selected = lbSel self
        if selected >= 0 then set section selected)
    for i = 0 to sections.Length - 1 do
        let title, _ = sections[i]
        lbAdd sidebar (if i = 6 then "Slider + progress" else title)
    lbSetSel sidebar 0

    createEffect (fun () ->
        let selected = get section
        let title, detail = sections[selected]
        setText header title
        setText description detail

        // Group boxes do not erase their interiors. Paint the cleared pane before showing the next page.
        for group in controls do
            for hwnd in group do hideCtrl hwnd
        damageAll ()
        paintNow ()
        for hwnd in controls[selected] do showCtrl hwnd)
    |> ignore

    runUI ()
