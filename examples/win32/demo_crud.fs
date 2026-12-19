/// 7GUIs Task 5 — a contact list with live surname-prefix filtering,
/// Create/Update/Delete, and File menu actions with last-document restoration.
[<AutoOpen>]
module DemoCrud

open System
open System.Buffers.Binary
open System.IO
open System.Text

// Keep the original .dat format: 64 slots of 64 bytes, with a little-endian
// used flag followed by 28-byte name and 32-byte surname (NUL-terminated ANSI).
let private slotSize = 64
let private capacity = 64
let private documentSize = slotSize * capacity

let private fieldBytes (bytes: byte[]) offset width =
    let field = ReadOnlySpan<byte>(bytes, offset, width)
    let endOfText = field.IndexOf 0uy
    if endOfText < 0 then field else field.Slice(0, endOfText)

let run () =
    let encoding =
        match CodePagesEncodingProvider.Instance.GetEncoding(0) with
        | null -> Encoding.UTF8
        | ansi -> ansi
    let encoder = encoding.GetEncoder()
    let data = Array.zeroCreate<byte> documentSize
    let filter = Array.zeroCreate<byte> 30
    let rowSlots = Array.zeroCreate<int> capacity
    let mutable filterLength = 0

    let storeText (buffer: byte[]) offset width (text: string) =
        let field = buffer.AsSpan(offset, width)
        field.Clear()
        encoder.Reset()
        let mutable charsUsed = 0
        let mutable bytesUsed = 0
        let mutable completed = false
        encoder.Convert(text.AsSpan(), field.Slice(0, width - 1), true, &charsUsed, &bytesUsed, &completed)
        bytesUsed

    let inUse slot = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(slot * slotSize, 4)) = 1
    let markSlot slot used = BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(slot * slotSize, 4), used)
    let name slot = encoding.GetString(fieldBytes data (slot * slotSize + 4) 28)
    let surname slot = encoding.GetString(fieldBytes data (slot * slotSize + 32) 32)
    let writeContact slot first last =
        storeText data (slot * slotSize + 4) 28 first |> ignore
        storeText data (slot * slotSize + 32) 32 last |> ignore
        markSlot slot 1

    let mutable lastPath = ""
    let iniName = Path.GetFullPath "crud.ini"
    let rememberPath path =
        lastPath <- path
        iniWrite iniName "crud" "LastFile" path |> ignore

    let readDoc path =
        try
            use stream = File.OpenRead path
            let document = Array.zeroCreate<byte> documentSize
            if stream.ReadAtLeast(document.AsSpan(), document.Length, false) = document.Length then
                document.CopyTo(data, 0)
                true
            else
                false
        with
        | :? IOException
        | :? UnauthorizedAccessException -> false

    let saveDoc path =
        try
            File.WriteAllBytes(path, data)
            rememberPath path
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

    let dataVersion = createSignal 0
    let count = createSignal 0
    let bump () = set dataVersion (get dataVersion + 1)
    let frm = newForm "Contacts - F#/.NET (7GUIs CRUD)" 440 420
    let contactsDescription = "Contacts (*.dat)"
    let contactsPattern = "*.dat"
    let saveAs () =
        saveFileDlg frm contactsDescription contactsPattern "dat" |> Option.iter saveDoc

    menuBar frm
    let fileMenu = menu frm "&File"
    menuItemA fileMenu "&Open...\tCtrl+O" 79 (fun () ->
        openFileDlg frm contactsDescription contactsPattern "dat"
        |> Option.iter (fun path ->
            if readDoc path then
                rememberPath path
                bump ()))
    menuItemA fileMenu "&Save\tCtrl+S" 83 (fun () ->
        if lastPath = "" then saveAs () else saveDoc lastPath)
    menuItem fileMenu "Save &As..." saveAs
    menuSep fileMenu
    menuItem fileMenu "E&xit" quitApp
    let helpMenu = menu frm "&Help"
    menuItem helpMenu "&About..." (fun () ->
        msgBox frm "About Contacts" "A 7GUIs CRUD written like a VB6 form, using F# and native Win32 controls.")
    menuDone frm

    frm.labelW <- 70
    textBoxOn frm "Filter prefix:" (fun self ->
        filterLength <- storeText filter 0 filter.Length (getText self)
        bump ())
    |> ignore
    spacer frm

    // Lay out the right column first so the list handler can fill its edits.
    let top = colStart frm
    colRight frm 190 top
    let nameEd = textBox frm "Name:"
    let surnameEd = textBox frm "Surname:"
    let rightBottom = frm.cy

    colLeft frm 190 top
    let list = listBox frm 8 (fun self ->
        let row = lbSel self
        if row >= 0 then
            let slot = rowSlots[row]
            setText nameEd (name slot)
            setText surnameEd (surname slot))
    colEnd frm (max frm.cy rightBottom)

    let storeEdits slot =
        writeContact slot (getText nameEd) (getText surnameEd)
        bump ()

    spacer frm
    button frm "&Create" (fun _ ->
        let mutable slot = 0
        while slot < capacity && inUse slot do slot <- slot + 1
        if slot < capacity then storeEdits slot)
    |> ignore
    button frm "&Update" (fun _ ->
        let row = lbSel list
        if row >= 0 then storeEdits rowSlots[row])
    |> ignore
    button frm "&Delete" (fun _ ->
        let row = lbSel list
        if row >= 0 then
            markSlot rowSlots[row] 0
            setText nameEd ""
            setText surnameEd ""
            bump ())
    |> ignore
    endRow frm
    statusBar frm "0 entries" |> ignore

    writeContact 0 "Hans" "Emil"
    writeContact 1 "Max" "Mustermann"
    writeContact 2 "Roman" "Tisch"

    let previousPath = iniValue iniName "crud" "LastFile"
    if previousPath <> "" && readDoc previousPath then lastPath <- previousPath

    createEffect (fun () ->
        get dataVersion |> ignore
        sendMsg list 0x184 0 0n |> ignore // LB_RESETCONTENT
        let prefix = ReadOnlySpan<byte>(filter, 0, filterLength)
        let mutable row = 0
        for slot = 0 to capacity - 1 do
            if inUse slot && (fieldBytes data (slot * slotSize + 32) 32).StartsWith(prefix) then
                lbAdd list $"{surname slot}, {name slot}"
                rowSlots[row] <- slot
                row <- row + 1
        set count row)
    |> ignore
    createEffect (fun () -> setStatus frm $"{get count} entries") |> ignore

    fitForm frm
    runForm ()
