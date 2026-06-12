/// 7GUIs Task 5 — CRUD — written the VB6 way against the forms layer:
/// a filter box, a name list, Name/Surname fields, Create/Update/Delete,
/// a menu bar and a status bar. Records are runtime data (user-typed
/// strings), stored in a VirtualAlloc arena of fixed 64-byte slots:
///   [0..3] used flag   [4..31] name (NUL-term)   [32..63] surname
/// The list is refreshed by an effect watching a data-version signal, and
/// the status bar entry count rides a second signal — change notification
/// flows through the reactive graph, the data lives in the arena.
[<AutoOpen>]
module DemoCrud

// ---- data arena ----
let arena = win32Call4 W32_VirtualAlloc 0 65536 0x3000 4   // COMMIT|RESERVE, RW
let maxRecs = 64
let recPtr (i: int) : int = arena + i * 64
let rowSlot (r: int) : int = ptrRead32 (arena + 8192 + r * 4)
let setRowSlot (r: int) (s: int) : unit = ptrWrite32 (arena + 8192 + r * 4) s
let filterBuf = arena + 12288
let composeBuf = arena + 12352
let statusBuf = arena + 12432

let copyZ (src: int) (dst: int) (maxn: int) : unit =
    let mutable i = 0
    let mutable go = true
    while go do
        let c = ptrRead8 (src + i)
        if c <> 0 && i < maxn - 1 then
            ptrWrite8 (dst + i) c
            i <- i + 1
        else go <- false
    ptrWrite8 (dst + i) 0

/// Does s start with the (NUL-terminated) prefix at pfx?
let prefixOk (pfx: int) (s: int) : bool =
    let mutable i = 0
    let mutable ok = true
    let mutable go = true
    while go do
        let c = ptrRead8 (pfx + i)
        if c = 0 then go <- false
        elif ptrRead8 (s + i) <> c then
            ok <- false
            go <- false
        else i <- i + 1
    ok

/// "Surname, Name" for the list row.
let composeRow (slot: int) : int =
    let mutable o = 0
    let mutable i = 0
    let mutable go = true
    while go do
        let c = ptrRead8 (recPtr slot + 32 + i)
        if c <> 0 then
            ptrWrite8 (composeBuf + o) c
            o <- o + 1
            i <- i + 1
        else go <- false
    ptrWrite8 (composeBuf + o) 44       // ','
    ptrWrite8 (composeBuf + o + 1) 32
    o <- o + 2
    i <- 0
    go <- true
    while go do
        let c = ptrRead8 (recPtr slot + 4 + i)
        if c <> 0 then
            ptrWrite8 (composeBuf + o) c
            o <- o + 1
            i <- i + 1
        else go <- false
    ptrWrite8 (composeBuf + o) 0
    composeBuf

let readEdit (ed: int) (dst: int) (maxn: int) : unit =
    let _ = win32Call3 W32_GetWindowTextA ed dst maxn
    ()

let findFree () : int =
    let mutable i = 0
    let mutable slot = -1
    while i < maxRecs do
        if slot < 0 && ptrRead32 (recPtr i) = 0 then slot <- i
        i <- i + 1
    slot

/// Repopulate the list from the arena through the filter; returns the count.
let refreshList (lst: int) : int =
    let _ = sendMsg lst 0x184 0 0                       // LB_RESETCONTENT
    let mutable row = 0
    let mutable i = 0
    while i < maxRecs do
        if ptrRead32 (recPtr i) = 1 && prefixOk filterBuf (recPtr i + 32) then
            let _ = sendMsg lst 0x180 0 (composeRow i)  // LB_ADDSTRING
            setRowSlot row i
            row <- row + 1
        i <- i + 1
    row

let seed (i: int) (nm: string) (sn: string) : unit =
    ptrWrite32 (recPtr i) 1
    copyZ (strData nm) (recPtr i + 4) 28
    copyZ (strData sn) (recPtr i + 32) 32

// ---- reactive plumbing: data version -> list refresh -> entry count ----
let dataVer = createSignal 0
let count = createSignal 0
let bump () = set dataVer (get dataVer + 1)

// ---- document persistence: the 4 KB slot region IS the file format ----
let lastPath = arena + 12500          // remembered document path (260 bytes)
let iniName = ".\\crud.ini"

let rememberPath (p: int) : unit =
    copyZ p lastPath 260
    iniWritePtr iniName "crud" "LastFile" lastPath

let saveDoc (p: int) : unit =
    if fileWrite p arena 4096 then rememberPath p

let loadDoc (p: int) : unit =
    if fileRead p arena 4096 > 0 then
        rememberPath p
        bump ()

// ---- the form ----
let frm = newForm "Contacts - fsc forms (7GUIs CRUD)" 440 420

let _ =
    menuBar frm
    let mFile = menu frm "&File"
    menuItemA mFile "&Open...\tCtrl+O" 79 (fun () ->
        let p = openFileDlg frm "Contacts (*.dat)" "*.dat" "dat"
        if p <> 0 then loadDoc p)
    menuItemA mFile "&Save\tCtrl+S" 83 (fun () ->
        if ptrRead8 lastPath <> 0 then saveDoc lastPath
        else
            let p = saveFileDlg frm "Contacts (*.dat)" "*.dat" "dat"
            if p <> 0 then saveDoc p)
    menuItem mFile "Save &As..." (fun () ->
        let p = saveFileDlg frm "Contacts (*.dat)" "*.dat" "dat"
        if p <> 0 then saveDoc p)
    menuSep mFile
    menuItem mFile "E&xit" (fun () -> quitApp ())
    let mHelp = menu frm "&Help"
    menuItem mHelp "&About..." (fun () ->
        msgBox frm "About Contacts" "A 7GUIs CRUD written like a VB6 form: compiled F#, raw Win32, no runtime.")
    menuDone frm

let _ = (frm.labelW <- 70)

let filterEd = textBoxOn frm "Filter prefix:" (fun self ->
    readEdit self filterBuf 30
    bump ())

let _ = spacer frm

// right column first so the list handler below can capture the edits
let top = colStart frm
let _ = colRight frm 190 top
let nameEd = textBox frm "Name:"
let surEd = textBox frm "Surname:"
let rightBot = frm.cy

let _ = colLeft frm 190 top
let lst = listBox frm 8 (fun self ->
    let row = lbSel self
    if row >= 0 then
        let slot = rowSlot row
        setTextPtr nameEd (recPtr slot + 4)
        setTextPtr surEd (recPtr slot + 32))
let leftBot = frm.cy
let _ = colEnd frm (if leftBot > rightBot then leftBot else rightBot)

let _ = spacer frm
let _ = button frm "&Create" (fun _ ->
    let slot = findFree ()
    if slot >= 0 then
        readEdit nameEd (recPtr slot + 4) 28
        readEdit surEd (recPtr slot + 32) 32
        ptrWrite32 (recPtr slot) 1
        bump ())
let _ = button frm "&Update" (fun _ ->
    let row = lbSel lst
    if row >= 0 then
        let slot = rowSlot row
        readEdit nameEd (recPtr slot + 4) 28
        readEdit surEd (recPtr slot + 32) 32
        bump ())
let _ = button frm "&Delete" (fun _ ->
    let row = lbSel lst
    if row >= 0 then
        ptrWrite32 (recPtr (rowSlot row)) 0
        setText nameEd ""
        setText surEd ""
        bump ())
let _ = endRow frm

let _ = statusBar frm "0 entries"

// seed before the effects run their initial pass
let _ =
    seed 0 "Hans" "Emil"
    seed 1 "Max" "Mustermann"
    seed 2 "Roman" "Tisch"

let _ = createEffect (fun () ->
    let _ = get dataVer
    set count (refreshList lst))

let _ = createEffect (fun () ->
    let n = get count
    let p = writeDigits statusBuf 0 n
    // " entries"
    ptrWrite8 (statusBuf + p) 32
    ptrWrite8 (statusBuf + p + 1) 101
    ptrWrite8 (statusBuf + p + 2) 110
    ptrWrite8 (statusBuf + p + 3) 116
    ptrWrite8 (statusBuf + p + 4) 114
    ptrWrite8 (statusBuf + p + 5) 105
    ptrWrite8 (statusBuf + p + 6) 101
    ptrWrite8 (statusBuf + p + 7) 115
    ptrWrite8 (statusBuf + p + 8) 0
    setStatusPtr frm statusBuf)

// reopen the last document (remembered in crud.ini), like a real app
let _ =
    let n = iniRead iniName "crud" "LastFile" lastPath 260
    if n > 0 then
        if fileRead lastPath arena 4096 > 0 then bump ()

let _ = fitForm frm
runForm ()
