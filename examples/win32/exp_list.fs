/// Experiment 3 — keyed list reconciliation against a LISTBOX.
/// The list state is a linked list of int keys (signals carry ints only, so
/// structured state lives in module mutables and a version signal triggers
/// the reconcile effect). The reconciler trims the common prefix and suffix,
/// then deletes/inserts only the middle — and preserves the SELECTED ITEM by
/// key across the edit (a naive repopulate loses it; even minimal edits move
/// it, since LB_GETCURSEL is an index, not an identity).
/// Console: per reconcile "R ops=<n> sel=<idx>\n" (n = deletes+inserts).
[<AutoOpen>]
module ExpList

type KList = KNil | KCons of int * KList

let labelOf (k: int) : string =
    if k = 1 then "Apple"
    elif k = 2 then "Banana"
    elif k = 3 then "Cherry"
    elif k = 4 then "Date"
    elif k = 5 then "Elderberry"
    elif k = 6 then "Apricot"
    else "Fig"

let rec klen (l: KList) : int =
    match l with KNil -> 0 | KCons (_, t) -> 1 + klen t

let rec keyAt (l: KList) (i: int) : int =
    match l with
    | KNil -> -1
    | KCons (k, t) -> if i = 0 then k else keyAt t (i - 1)

let rec kfind (l: KList) (k: int) : int =
    match l with
    | KNil -> -1
    | KCons (h, t) ->
        if h = k then 0
        else
            let r = kfind t k
            if r < 0 then -1 else 1 + r

let rec putN (n: int) : unit =
    if n >= 10 then putN (n / 10)
    win32Putc (48 + n % 10)

// listbox edit messages
let lbInsert (lb: int) (i: int) (k: int) : unit =
    let _ = sendMsg lb 0x181 i (strData (labelOf k))   // LB_INSERTSTRING
    ()
let lbDelete (lb: int) (i: int) : unit =
    let _ = sendMsg lb 0x182 i 0                       // LB_DELETESTRING
    ()

// ---- reconciler ----
let mutable shadow : KList = KNil    // what the LISTBOX currently shows
let mutable target : KList = KNil    // what it should show
let version = createSignal 0

let reconcile (lb: int) : unit =
    let oldN = klen shadow
    let newN = klen target
    // selection identity (key), not index
    let sel = lbSel lb
    let selKey = if sel >= 0 && sel < oldN then keyAt shadow sel else -1
    // common prefix
    let mutable pre = 0
    while pre < oldN && pre < newN && keyAt shadow pre = keyAt target pre do
        pre <- pre + 1
    // common suffix (not overlapping the prefix)
    let mutable suf = 0
    while suf < oldN - pre && suf < newN - pre
          && keyAt shadow (oldN - 1 - suf) = keyAt target (newN - 1 - suf) do
        suf <- suf + 1
    // delete the stale middle, insert the new middle
    let mutable ops = 0
    let mutable d = 0
    while d < oldN - pre - suf do
        lbDelete lb pre
        ops <- ops + 1
        d <- d + 1
    let mutable i = pre
    while i < newN - suf do
        lbInsert lb i (keyAt target i)
        ops <- ops + 1
        i <- i + 1
    // restore selection by key
    let newSel = if selKey >= 0 then kfind target selKey else -1
    if newSel >= 0 then lbSetSel lb newSel
    shadow <- target
    win32Putc 82; win32Putc 32                          // "R "
    win32Putc 111; win32Putc 112; win32Putc 115; win32Putc 61   // "ops="
    putN ops
    win32Putc 32; win32Putc 115; win32Putc 101; win32Putc 108; win32Putc 61  // " sel="
    (if newSel < 0 then win32Putc 45 else putN newSel)
    win32Putc 10

// ---- UI ----
let _ = createUIWindow "List Reconcile Experiment" 480 260 (rgb 240 240 240)

let selLbl = addLabel "(none)" 200 26 150 18
let _ = addLabel "Selected:" 200 6 80 18

let lb = addListbox 16 8 160 200 (fun self ->
    let buf = win32Scratch () + 704
    lbText self (lbSel self) buf
    setTextPtr selLbl buf)

createEffect (fun () ->
    let _ = get version
    reconcile lb)

let bump () = set version (get version + 1)

// initial content: Apple Banana Cherry Date Elderberry
target <- KCons (1, KCons (2, KCons (3, KCons (4, KCons (5, KNil)))))
bump ()

let _ = addButton "Insert Apricot@0" 200 60 150 26 (fun _ ->
    target <- KCons (6, shadow)
    bump ())

let rec dropAt (l: KList) (i: int) : KList =
    match l with
    | KNil -> KNil
    | KCons (k, t) -> if i = 0 then t else KCons (k, dropAt t (i - 1))

let _ = addButton "Remove 2nd" 200 92 150 26 (fun _ ->
    target <- dropAt shadow 1
    bump ())

let rec append7 (l: KList) : KList =
    match l with
    | KNil -> KCons (7, KNil)
    | KCons (k, t) -> KCons (k, append7 t)

let _ = addButton "Append Fig" 200 124 150 26 (fun _ ->
    target <- append7 shadow
    bump ())

runUI ()
