/// Experiment 3 — keyed listbox reconciliation. Trim a common prefix and
/// suffix, edit only the changed middle, and restore selection by item key.
/// Console: R ops=<deletes+inserts> sel=<index> (-1 means no selection).
[<AutoOpen>]
module ExpList

[<Struct>]
type private Item = { Key: int; Text: string }

let run () =
    let mutable nextKey = 0
    let newItem text =
        nextKey <- nextKey + 1
        { Key = nextKey; Text = text }

    let mutable shadow: Item array = [||]
    let mutable target = shadow
    let version = createSignal 0

    createUIWindow "List Reconcile Experiment" 480 260 (rgb 240 240 240) |> ignore
    let selectionLabel = addLabel "(none)" 200 26 150 18
    addLabel "Selected:" 200 6 80 18 |> ignore

    let showSelection lb =
        let selected = lbSel lb
        setText selectionLabel (if selected < 0 then "(none)" else lbItemText lb selected)

    let lb = addListbox 16 8 160 200 showSelection

    createEffect (fun () ->
        get version |> ignore
        let oldCount = shadow.Length
        let newCount = target.Length
        let selection = lbSel lb
        let mutable prefix = 0
        while prefix < oldCount && prefix < newCount && shadow[prefix].Key = target[prefix].Key do
            prefix <- prefix + 1

        let mutable suffix = 0
        while suffix < oldCount - prefix && suffix < newCount - prefix
              && shadow[oldCount - 1 - suffix].Key = target[newCount - 1 - suffix].Key do
            suffix <- suffix + 1

        let removed = oldCount - prefix - suffix
        let inserted = newCount - prefix - suffix
        for _ in 1 .. removed do
            lbDelete lb prefix
        for i = prefix to newCount - suffix - 1 do
            lbInsert lb i target[i].Text

        let newSelection =
            if selection < 0 then -1
            else
                let key = shadow[selection].Key
                defaultArg (Array.tryFindIndex (fun item -> item.Key = key) target) -1
        lbSetSel lb newSelection
        showSelection lb
        shadow <- target
        printfn "R ops=%d sel=%d" (removed + inserted) newSelection) |> ignore

    let show rows =
        target <- rows
        set version (get version + 1)

    show [| newItem "Apple"; newItem "Banana"; newItem "Cherry"; newItem "Date"; newItem "Elderberry" |]

    addButton "Insert Apricot@0" 200 60 150 26 (fun _ ->
        show (Array.insertAt 0 (newItem "Apricot") shadow)) |> ignore

    addButton "Remove 2nd" 200 92 150 26 (fun _ ->
        show (if shadow.Length > 1 then Array.removeAt 1 shadow else shadow)) |> ignore

    addButton "Append Fig" 200 124 150 26 (fun _ ->
        show (Array.insertAt shadow.Length (newItem "Fig") shadow)) |> ignore

    runUI ()
