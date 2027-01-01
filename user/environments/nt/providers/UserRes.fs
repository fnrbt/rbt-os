/// Pure-F# User32 Resources, Menus, Accelerators, Icons/Cursors, Dialogs, and wsprintf
/// engine for unified single-heap `rbt_nt.dll` (Wave 2 Milestone 3: 100% Crysis + 100% comctl32).
///
/// Design invariants:
/// - 100% pure F#, zero C production code, compiles cleanly under `rbtc --define RBT_NT` and .NET FSI.
/// - Zero pixel bytes on the moving GC heap: every HICON/HCURSOR/HBITMAP allocates off-heap
///   storage through `GdiBitmap` backed by `EnvironmentBuffers.BufRef` + GC cleaners.
/// - Zero module-level indirect calls (`rejectForeignInitialization` clean).
module RbtUserRes

open RbtGdiMem
open RbtGdiTypes
open RbtGdiFont
open RbtGdiRaster
open RbtUserTypes
open RbtUserCore

// ---- Resource, Menu, Icon, Accelerator & Dialog Constants ----

[<Literal>]
let RT_BITMAP = 2
[<Literal>]
let RT_ICON = 3
[<Literal>]
let RT_MENU = 4
[<Literal>]
let RT_DIALOG = 5
[<Literal>]
let RT_STRING = 6
[<Literal>]
let RT_ACCELERATOR = 9

// Menu flags
[<Literal>]
let MF_BYCOMMAND = 0x00000000u
[<Literal>]
let MF_BYPOSITION = 0x00000400u
[<Literal>]
let MF_ENABLED = 0x00000000u
[<Literal>]
let MF_GRAYED = 0x00000001u
[<Literal>]
let MF_DISABLED = 0x00000002u
[<Literal>]
let MF_UNCHECKED = 0x00000000u
[<Literal>]
let MF_CHECKED = 0x00000008u
[<Literal>]
let MF_POPUP = 0x00000010u
[<Literal>]
let MF_HILITE = 0x00000080u
[<Literal>]
let MF_OWNERDRAW = 0x00000100u
[<Literal>]
let MF_SEPARATOR = 0x00000800u

// Image & DrawIconEx flags
[<Literal>]
let IMAGE_BITMAP = 0
[<Literal>]
let IMAGE_ICON = 1
[<Literal>]
let IMAGE_CURSOR = 2
[<Literal>]
let LR_COPYDELETEORG = 0x0008u
[<Literal>]
let DI_MASK = 0x0001
[<Literal>]
let DI_IMAGE = 0x0002
[<Literal>]
let DI_NORMAL = 0x0003

// DrawState flags
[<Literal>]
let DST_COMPLEX = 0x0000
[<Literal>]
let DST_TEXT = 0x0001
[<Literal>]
let DST_PREFIXTEXT = 0x0002
[<Literal>]
let DST_ICON = 0x0003
[<Literal>]
let DST_BITMAP = 0x0004
[<Literal>]
let DSS_DISABLED = 0x0020

// Accelerator flags
[<Literal>]
let FVIRTKEY = 0x01
[<Literal>]
let FSHIFT = 0x04
[<Literal>]
let FCONTROL = 0x08
[<Literal>]
let FALT = 0x10

// Dialog template flags
[<Literal>]
let DS_SETFONT = 0x0040u
[<Literal>]
let DS_FIXEDSYS = 0x0008u

// ScrollBarInfo constants
[<Literal>]
let OBJID_HSCROLL = -6 // 0xFFFFFFFA
[<Literal>]
let OBJID_VSCROLL = -5 // 0xFFFFFFFB
[<Literal>]
let OBJID_CLIENT = -4  // 0xFFFFFFFC
[<Literal>]
let STATE_SYSTEM_INVISIBLE = 0x00008000u

// Handle tags (disjoint from TagDC=0x10000, TagObj=0x20000, TagHwnd=0x40000, TagHook=0x50000)
[<Literal>]
let private TagMenu = 0x00060000L
[<Literal>]
let private TagIcon = 0x00080000L
[<Literal>]
let private TagAccel = 0x00090000L

[<Literal>]
let private MaxMenus = 256
[<Literal>]
let private MaxMenuItems = 64
[<Literal>]
let private MaxIcons = 256
[<Literal>]
let private MaxAccels = 64
[<Literal>]
let private MaxRegModules = 32
[<Literal>]
let private MaxRegResources = 128

// ---- Strongly-Typed In-Memory Resource Objects ----

type MenuItem =
    { mutable Active: bool
      mutable Id: int64
      mutable SubMenu: int64
      mutable Flags: uint32
      mutable Text: int[] }

type UserMenu =
    { Handle: int64
      IsPopup: bool
      mutable Items: MenuItem[]
      mutable Count: int }

type private MenuSlot =
    { mutable Gen: int
      mutable Value: UserMenu option }

type UserIcon =
    { Handle: int64
      IsIcon: bool
      HotspotX: int
      HotspotY: int
      Width: int
      Height: int
      mutable MaskBmp: int64
      mutable ColorBmp: int64
      IsStock: bool }

type private IconSlot =
    { mutable Gen: int
      mutable Value: UserIcon option }

type AccelEntry =
    { FVirt: int
      Key: int
      Cmd: int }

type UserAccel =
    { Handle: int64
      Entries: AccelEntry[] }

type private AccelSlot =
    { mutable Gen: int
      mutable Value: UserAccel option }

type RegisteredRes =
    { mutable Active: bool
      mutable HInst: int64
      mutable ResType: int
      mutable ResId: int
      mutable ResName: int[]
      mutable DataPtr: int64
      mutable DataSize: int }

// ---- Module State (Zero-Lambda Top-Level Init) ----

let mutable private resInit = false
let mutable private menuTable : MenuSlot[] = Array.zeroCreate 0
let mutable private iconTable : IconSlot[] = Array.zeroCreate 0
let mutable private accelTable : AccelSlot[] = Array.zeroCreate 0
let mutable private regModules : int64[] = Array.zeroCreate 0
let mutable private regResources : RegisteredRes[] = Array.zeroCreate 0

let private isIntRes (p: int64) : bool =
    p > 0L && (p &&& (~~~0xFFFFL)) = 0L

let rec resetUserRes () : unit =
    if resInit then
        // Free every icon's owned off-heap GDI bitmaps cleanly!
        for i = 0 to iconTable.Length - 1 do
            match iconTable.[i].Value with
            | Some ic ->
                if ic.MaskBmp <> 0L then
                    let _ = deleteObject ic.MaskBmp
                    ic.MaskBmp <- 0L
                if ic.ColorBmp <> 0L then
                    let _ = deleteObject ic.ColorBmp
                    ic.ColorBmp <- 0L
                iconTable.[i].Value <- None
            | None -> ()
        for i = 0 to menuTable.Length - 1 do
            menuTable.[i].Value <- None
        for i = 0 to accelTable.Length - 1 do
            accelTable.[i].Value <- None
        for i = 0 to regModules.Length - 1 do
            regModules.[i] <- 0L
        for i = 0 to regResources.Length - 1 do
            regResources.[i].Active <- false
    resInit <- false

let ensureResInit () : unit =
    ensureUserInit ()
    if not resInit then
        resInit <- true
        menuTable <- Array.init MaxMenus (fun _ -> { Gen = 1; Value = None })
        iconTable <- Array.init MaxIcons (fun _ -> { Gen = 1; Value = None })
        accelTable <- Array.init MaxAccels (fun _ -> { Gen = 1; Value = None })
        regModules <- Array.zeroCreate MaxRegModules
        regResources <- Array.init MaxRegResources (fun _ ->
            { Active = false; HInst = 0L; ResType = 0; ResId = 0; ResName = Array.zeroCreate 0; DataPtr = 0L; DataSize = 0 })
        setUserResResetHook resetUserRes

// ---- In-Process Resource & Safe PE `.rsrc` Registry ----

let registerModuleBase (hInst: int64) : bool =
    ensureResInit ()
    if hInst <= 0L then false
    else
        let mutable i = 0
        let mutable exists = false
        let mutable freeIdx = -1
        while i < regModules.Length && not exists do
            if regModules.[i] = hInst then exists <- true
            elif regModules.[i] = 0L && freeIdx < 0 then freeIdx <- i
            i <- i + 1
        if exists then true
        elif freeIdx >= 0 then
            regModules.[freeIdx] <- hInst
            true
        else false

let private isRegisteredModule (hInst: int64) : bool =
    ensureResInit ()
    if hInst <= 0L then false
    else
        let mutable i = 0
        let mutable found = false
        while i < regModules.Length && not found do
            if regModules.[i] = hInst then found <- true
            i <- i + 1
        found

let registerResource (hInst: int64) (resType: int) (resId: int) (resName: int[]) (dataPtr: int64) (dataSize: int) : bool =
    ensureResInit ()
    if dataPtr <= 0L || dataSize <= 0 then false
    else
        let mutable slot = -1
        let mutable i = 0
        while i < regResources.Length && slot < 0 do
            let r = regResources.[i]
            if r.Active && r.HInst = hInst && r.ResType = resType then
                if resId > 0 && r.ResId = resId then slot <- i
                elif resId = 0 && r.ResId = 0 && sameCodeUnitsCI r.ResName resName then slot <- i
            i <- i + 1
        if slot < 0 then
            i <- 0
            while i < regResources.Length && slot < 0 do
                if not regResources.[i].Active then slot <- i
                i <- i + 1
        if slot < 0 then false
        else
            let r = regResources.[slot]
            r.Active <- true
            r.HInst <- hInst
            r.ResType <- resType
            r.ResId <- resId
            r.ResName <- resName
            r.DataPtr <- dataPtr
            r.DataSize <- dataSize
            true

/// Safely walk a registered in-memory PE32+ image's `.rsrc` 3-level resource directory.
let private findPeResourceEntry (rsrcBase: int64) (dirOffset: int64) (wantId: int) (wantName: int[] option) : int64 =
    let dirAddr = rsrcBase + dirOffset
    let namedCount = ptrRead16 (dirAddr + 12L)
    let idCount = ptrRead16 (dirAddr + 14L)
    let entriesStart = dirAddr + 16L
    match wantName with
    | Some nm ->
        let mutable i = 0
        let mutable found = -1L
        while i < namedCount && found < 0L do
            let eAddr = entriesStart + int64 i * 8L
            let nameOff = int64 (ptrReadU32 eAddr &&& 0x7FFFFFFFu)
            let strAddr = rsrcBase + nameOff
            let strLen = ptrRead16 strAddr
            if strLen = nm.Length then
                let mutable eq = true
                let mutable k = 0
                while k < strLen && eq do
                    if asciiUpper (ptrRead16 (strAddr + 2L + int64 k * 2L)) <> asciiUpper nm.[k] then
                        eq <- false
                    k <- k + 1
                if eq then found <- int64 (ptrReadU32 (eAddr + 4L))
            i <- i + 1
        found
    | None ->
        let mutable i = 0
        let mutable found = -1L
        while i < idCount && found < 0L do
            let eAddr = entriesStart + int64 (namedCount + i) * 8L
            let eid = int (ptrReadU32 eAddr)
            if eid = wantId then
                found <- int64 (ptrReadU32 (eAddr + 4L))
            i <- i + 1
        found

let private findPeResource (hMod: int64) (resType: int) (resId: int) (resName: int[] option) : (int64 * int) option =
    if not (isRegisteredModule hMod) || not (validRange hMod 64L) then None
    elif ptrRead16 hMod <> 0x5A4D then None // "MZ"
    else
        let lf = int64 (ptrRead32 (hMod + 60L))
        if lf < 64L || lf > 4096L then None
        elif ptrRead32 (hMod + lf) <> 0x00004550 then None // "PE\0\0"
        else
            let optMagic = ptrRead16 (hMod + lf + 24L)
            if optMagic <> 0x020B then None // PE32+
            else
                // DataDirectory[2] (Resource Table) is at OptionalHeader + 112 + 2*8 = +128
                let rsrcRva = int64 (ptrReadU32 (hMod + lf + 24L + 128L))
                let rsrcSize = int (ptrReadU32 (hMod + lf + 24L + 132L))
                if rsrcRva <= 0L || rsrcSize < 16 then None
                else
                    let rsrcBase = hMod + rsrcRva
                    let l1 = findPeResourceEntry rsrcBase 0L resType None
                    if l1 < 0L || (l1 &&& 0x80000000L) = 0L then None
                    else
                        let l2 = findPeResourceEntry rsrcBase (l1 &&& 0x7FFFFFFFL) resId resName
                        if l2 < 0L || (l2 &&& 0x80000000L) = 0L then None
                        else
                            // Pick first language entry
                            let l3Dir = rsrcBase + (l2 &&& 0x7FFFFFFFL)
                            let l3Count = ptrRead16 (l3Dir + 12L) + ptrRead16 (l3Dir + 14L)
                            if l3Count <= 0 then None
                            else
                                let dataEntryOff = int64 (ptrReadU32 (l3Dir + 20L))
                                if (dataEntryOff &&& 0x80000000L) <> 0L then None
                                else
                                    let de = rsrcBase + dataEntryOff
                                    let dataRva = int64 (ptrReadU32 de)
                                    let dataSize = int (ptrReadU32 (de + 4L))
                                    if dataRva > 0L && dataSize > 0 then Some (hMod + dataRva, dataSize)
                                    else None

let findResourceData (hInst: int64) (resType: int) (nameOrIdPtr: int64) (wide: bool) : (int64 * int) option =
    ensureResInit ()
    if nameOrIdPtr = 0L then None
    else
        let isId = isIntRes nameOrIdPtr
        let wantId = if isId then int (nameOrIdPtr &&& 0xFFFFL) else 0
        let wantName =
            if isId then None
            else Some (if wide then readWideCodeUnits nameOrIdPtr 256 else readAnsiCodeUnits nameOrIdPtr 256)
        // 1. Check explicit in-process resource registry first
        let mutable i = 0
        let mutable found : (int64 * int) option = None
        while i < regResources.Length && found.IsNone do
            let r = regResources.[i]
            if r.Active && r.ResType = resType && (r.HInst = hInst || r.HInst = 0L) then
                let hit =
                    if isId then r.ResId = wantId
                    else
                        match wantName with
                        | Some nm -> r.ResId = 0 && sameCodeUnitsCI r.ResName nm
                        | None -> false
                if hit then found <- Some (r.DataPtr, r.DataSize)
            i <- i + 1
        match found with
        | Some x -> Some x
        | None -> findPeResource hInst resType wantId wantName

// ---- In-Memory Menu Engine (HMENU) ----

let lookupMenu (hMenu: int64) : UserMenu option =
    ensureResInit ()
    if (hMenu &&& 0x000F0000L) = TagMenu then
        let slot = int (hMenu &&& 0xFFFFL)
        let gen = int ((hMenu >>> 20) &&& 0x7FFFL)
        if slot >= 0 && slot < MaxMenus then
            let entry = menuTable.[slot]
            if entry.Gen = gen then entry.Value else None
        else None
    else None

let createMenuCore (isPopup: bool) : int64 =
    ensureResInit ()
    let mutable i = 0
    let mutable found = -1
    while i < MaxMenus && found < 0 do
        if menuTable.[i].Value.IsNone then found <- i
        i <- i + 1
    if found < 0 then 0L
    else
        let slot = menuTable.[found]
        let handle = TagMenu ||| (int64 slot.Gen <<< 20) ||| int64 found
        let items = Array.init MaxMenuItems (fun _ ->
            { Active = false; Id = 0L; SubMenu = 0L; Flags = 0u; Text = Array.zeroCreate 0 })
        slot.Value <- Some { Handle = handle; IsPopup = isPopup; Items = items; Count = 0 }
        handle

let rec destroyMenuCore (hMenu: int64) : bool =
    match lookupMenu hMenu with
    | None -> false
    | Some m ->
        for i = 0 to m.Count - 1 do
            let it = m.Items.[i]
            if it.Active && it.SubMenu <> 0L then
                let _ = destroyMenuCore it.SubMenu
                it.SubMenu <- 0L
        let slot = int (hMenu &&& 0xFFFFL)
        menuTable.[slot].Value <- None
        menuTable.[slot].Gen <- if menuTable.[slot].Gen >= 32000 then 1 else menuTable.[slot].Gen + 1
        true

let appendMenuWCore (hMenu: int64) (flags: uint32) (idOrSub: int64) (lpNewItem: int64) : bool =
    match lookupMenu hMenu with
    | None -> false
    | Some m ->
        if m.Count >= MaxMenuItems then false
        else
            let it = m.Items.[m.Count]
            it.Active <- true
            it.Flags <- flags
            if (flags &&& MF_POPUP) <> 0u then
                it.SubMenu <- idOrSub
                it.Id <- idOrSub
            else
                it.SubMenu <- 0L
                it.Id <- idOrSub
            if (flags &&& (MF_SEPARATOR ||| MF_OWNERDRAW)) <> 0u || lpNewItem = 0L then
                it.Text <- Array.zeroCreate 0
            else
                it.Text <- readWideCodeUnits lpNewItem 256
            m.Count <- m.Count + 1
            true

let rec private findMenuItem (m: UserMenu) (idOrPos: int64) (byPos: bool) : (UserMenu * int) option =
    if byPos then
        let p = int idOrPos
        if p >= 0 && p < m.Count && m.Items.[p].Active then Some (m, p)
        else None
    else
        let mutable i = 0
        let mutable found : (UserMenu * int) option = None
        while i < m.Count && found.IsNone do
            let it = m.Items.[i]
            if it.Active then
                if it.SubMenu = 0L && it.Id = idOrPos then
                    found <- Some (m, i)
                elif it.SubMenu <> 0L then
                    match lookupMenu it.SubMenu with
                    | Some sub -> found <- findMenuItem sub idOrPos false
                    | None -> ()
            i <- i + 1
        found

let deleteMenuCore (hMenu: int64) (uPos: int64) (uFlags: uint32) : bool =
    match lookupMenu hMenu with
    | None -> false
    | Some root ->
        let byPos = (uFlags &&& MF_BYPOSITION) <> 0u
        match findMenuItem root uPos byPos with
        | None -> false
        | Some (m, idx) ->
            let removed = m.Items.[idx]
            if removed.SubMenu <> 0L then
                let _ = destroyMenuCore removed.SubMenu
                ()
            let mutable k = idx
            while k < m.Count - 1 do
                m.Items.[k] <- m.Items.[k + 1]
                k <- k + 1
            m.Count <- m.Count - 1
            m.Items.[m.Count] <- { Active = false; Id = 0L; SubMenu = 0L; Flags = 0u; Text = Array.zeroCreate 0 }
            true

let checkMenuItemCore (hMenu: int64) (uId: int64) (uCheck: uint32) : int64 =
    match lookupMenu hMenu with
    | None -> -1L
    | Some root ->
        let byPos = (uCheck &&& MF_BYPOSITION) <> 0u
        match findMenuItem root uId byPos with
        | None -> -1L
        | Some (m, idx) ->
            let it = m.Items.[idx]
            let prev = it.Flags &&& MF_CHECKED
            if (uCheck &&& MF_CHECKED) <> 0u then
                it.Flags <- it.Flags ||| MF_CHECKED
            else
                it.Flags <- it.Flags &&& (~~~MF_CHECKED)
            int64 prev

let checkMenuRadioItemCore (hMenu: int64) (first: int64) (last: int64) (check: int64) (uFlags: uint32) : bool =
    match lookupMenu hMenu with
    | None -> false
    | Some m ->
        let byPos = (uFlags &&& MF_BYPOSITION) <> 0u
        let mutable anyHit = false
        for i = 0 to m.Count - 1 do
            let it = m.Items.[i]
            if it.Active then
                let key = if byPos then int64 i else it.Id
                if key >= first && key <= last then
                    if key = check then
                        it.Flags <- it.Flags ||| MF_CHECKED
                        anyHit <- true
                    else
                        it.Flags <- it.Flags &&& (~~~MF_CHECKED)
        anyHit

let enableMenuItemCore (hMenu: int64) (uId: int64) (uEnable: uint32) : int64 =
    match lookupMenu hMenu with
    | None -> -1L
    | Some root ->
        let byPos = (uEnable &&& MF_BYPOSITION) <> 0u
        match findMenuItem root uId byPos with
        | None -> -1L
        | Some (m, idx) ->
            let it = m.Items.[idx]
            let prev = it.Flags &&& (MF_GRAYED ||| MF_DISABLED)
            it.Flags <- (it.Flags &&& (~~~(MF_GRAYED ||| MF_DISABLED))) ||| (uEnable &&& (MF_GRAYED ||| MF_DISABLED))
            int64 prev

let getMenuStateCore (hMenu: int64) (uId: int64) (uFlags: uint32) : int64 =
    match lookupMenu hMenu with
    | None -> -1L
    | Some root ->
        let byPos = (uFlags &&& MF_BYPOSITION) <> 0u
        match findMenuItem root uId byPos with
        | None -> -1L
        | Some (m, idx) ->
            let it = m.Items.[idx]
            if it.SubMenu <> 0L then
                let subCount =
                    match lookupMenu it.SubMenu with
                    | Some sub -> sub.Count
                    | None -> 0
                int64 (((uint32 (subCount &&& 0xFF)) <<< 8) ||| (it.Flags &&& 0xFFu))
            else
                int64 (it.Flags &&& 0xFFFFu)

let getSubMenuCore (hMenu: int64) (nPos: int) : int64 =
    match lookupMenu hMenu with
    | Some m when nPos >= 0 && nPos < m.Count && m.Items.[nPos].Active -> m.Items.[nPos].SubMenu
    | _ -> 0L

let private buildStandardSysMenu () : int64 =
    let h = createMenuCore true
    if h <> 0L then
        match lookupMenu h with
        | Some m ->
            let addItem id flags text =
                if m.Count < MaxMenuItems then
                    let it = m.Items.[m.Count]
                    it.Active <- true; it.Id <- id; it.SubMenu <- 0L
                    it.Flags <- flags; it.Text <- stringToCodeUnits text
                    m.Count <- m.Count + 1
            addItem 0xF120L MF_ENABLED "&Restore"
            addItem 0xF010L MF_ENABLED "&Move"
            addItem 0xF000L MF_ENABLED "&Size"
            addItem 0xF020L MF_ENABLED "Mi&nimize"
            addItem 0xF030L MF_ENABLED "Ma&ximize"
            addItem 0L MF_SEPARATOR ""
            addItem 0xF060L MF_ENABLED "&Close"
        | None -> ()
    h

let getSystemMenuCore (hwnd: int64) (bRevert: bool) : int64 =
    match lookupWindow hwnd with
    | None -> 0L
    | Some w ->
        if bRevert then
            if w.SysMenu <> 0L then
                let _ = destroyMenuCore w.SysMenu
                w.SysMenu <- 0L
            0L
        else
            if w.SysMenu = 0L || (lookupMenu w.SysMenu).IsNone then
                w.SysMenu <- buildStandardSysMenu ()
            w.SysMenu

let setMenuCore (hwnd: int64) (hMenu: int64) : bool =
    match lookupWindow hwnd with
    | None -> false
    | Some w ->
        if hMenu <> 0L && (lookupMenu hMenu).IsNone then false
        else
            w.Menu <- hMenu
            true

let trackPopupMenuCore (hMenu: int64) (_uFlags: uint32) (_x: int) (_y: int) (hwnd: int64) : int64 =
    match lookupMenu hMenu with
    | None -> 0L
    | Some _ ->
        if hwnd <> 0L then
            let _ = sendMessage hwnd WM_INITMENUPOPUP hMenu 0L
            ()
        0L

/// Parse a binary Win32 RT_MENU template (MENUHEADER + MENUITEMTEMPLATE items).
let rec private parseMenuItems (ptr: int64) (endPtr: int64) (hMenu: int64) : int64 =
    let mutable p = ptr
    let mutable doneLevel = false
    while p + 4L <= endPtr && not doneLevel do
        let mtOption = ptrRead16 p
        p <- p + 2L
        let isPopup = (mtOption &&& 0x0010) <> 0
        let isEnd = (mtOption &&& 0x0080) <> 0
        let itemId =
            if isPopup then 0L
            else
                let id = int64 (ptrRead16 p)
                p <- p + 2L
                id
        let textStart = p
        let mutable ch = if p + 2L <= endPtr then ptrRead16 p else 0
        while ch <> 0 && p + 2L <= endPtr do
            p <- p + 2L
            ch <- if p + 2L <= endPtr then ptrRead16 p else 0
        if p + 2L <= endPtr then p <- p + 2L
        if isPopup then
            let sub = createMenuCore true
            p <- parseMenuItems p endPtr sub
            let _ = appendMenuWCore hMenu (uint32 (mtOption &&& (~~~0x0080))) sub textStart
            ()
        else
            let flags =
                if itemId = 0L && ptrRead16 textStart = 0 then MF_SEPARATOR
                else uint32 (mtOption &&& (~~~0x0080))
            let _ = appendMenuWCore hMenu flags itemId textStart
            ()
        if isEnd then doneLevel <- true
    p

let loadMenuCore (hInst: int64) (lpMenuName: int64) (wide: bool) : int64 =
    match findResourceData hInst RT_MENU lpMenuName wide with
    | None -> 0L
    | Some (dataPtr, dataSize) ->
        if dataSize < 4 then 0L
        else
            let version = ptrRead16 dataPtr
            let headerSize = ptrRead16 (dataPtr + 2L)
            if version <> 0 then 0L
            else
                let hMenu = createMenuCore false
                if hMenu <> 0L then
                    let _ = parseMenuItems (dataPtr + 4L + int64 headerSize) (dataPtr + int64 dataSize) hMenu
                    ()
                hMenu

// ---- In-Memory Accelerator Engine (HACCEL) ----

let lookupAccel (hAccel: int64) : UserAccel option =
    ensureResInit ()
    if (hAccel &&& 0x000F0000L) = TagAccel then
        let slot = int (hAccel &&& 0xFFFFL)
        let gen = int ((hAccel >>> 20) &&& 0x7FFFL)
        if slot >= 0 && slot < MaxAccels then
            let entry = accelTable.[slot]
            if entry.Gen = gen then entry.Value else None
        else None
    else None

let createAccelTableFromEntries (entries: AccelEntry[]) : int64 =
    ensureResInit ()
    let mutable i = 0
    let mutable found = -1
    while i < MaxAccels && found < 0 do
        if accelTable.[i].Value.IsNone then found <- i
        i <- i + 1
    if found < 0 then 0L
    else
        let slot = accelTable.[found]
        let handle = TagAccel ||| (int64 slot.Gen <<< 20) ||| int64 found
        slot.Value <- Some { Handle = handle; Entries = entries }
        handle

let destroyAccelCore (hAccel: int64) : bool =
    match lookupAccel hAccel with
    | None -> false
    | Some _ ->
        let slot = int (hAccel &&& 0xFFFFL)
        accelTable.[slot].Value <- None
        accelTable.[slot].Gen <- if accelTable.[slot].Gen >= 32000 then 1 else accelTable.[slot].Gen + 1
        true

let loadAcceleratorsCore (hInst: int64) (lpTableName: int64) (wide: bool) : int64 =
    match findResourceData hInst RT_ACCELERATOR lpTableName wide with
    | None -> 0L
    | Some (dataPtr, dataSize) ->
        // Win32 RT_ACCELERATOR entries are 8 bytes each: u16 fFlags, u16 wAnsi, u16 wId, u16 padding
        let maxEntries = dataSize / 8
        if maxEntries <= 0 then 0L
        else
            let tmp : AccelEntry[] = Array.zeroCreate maxEntries
            let mutable count = 0
            let mutable stop = false
            while count < maxEntries && not stop do
                let e = dataPtr + int64 count * 8L
                let fVirt = ptrRead16 e
                let key = ptrRead16 (e + 2L)
                let cmd = ptrRead16 (e + 4L)
                tmp.[count] <- { FVirt = fVirt &&& 0x7F; Key = key; Cmd = cmd }
                count <- count + 1
                if (fVirt &&& 0x80) <> 0 then stop <- true
            let out : AccelEntry[] = Array.zeroCreate count
            for i = 0 to count - 1 do out.[i] <- tmp.[i]
            createAccelTableFromEntries out

let translateAcceleratorCore (hwnd: int64) (hAccel: int64) (m: QueuedMsg) : bool =
    if m.Message <> WM_KEYDOWN && m.Message <> WM_SYSKEYDOWN && m.Message <> WM_CHAR then false
    else
        match lookupAccel hAccel with
        | None -> false
        | Some acc ->
            let shiftDown = (getKeyStateScoped VK_SHIFT &&& 0x8000) <> 0
            let ctrlDown = (getKeyStateScoped VK_CONTROL &&& 0x8000) <> 0
            let altDown = (getKeyStateScoped VK_MENU &&& 0x8000) <> 0
            let vk = int (m.WParam &&& 0xFFFFL)
            let mutable i = 0
            let mutable matched = -1
            while i < acc.Entries.Length && matched < 0 do
                let e = acc.Entries.[i]
                let isVirt = (e.FVirt &&& FVIRTKEY) <> 0
                if isVirt && (m.Message = WM_KEYDOWN || m.Message = WM_SYSKEYDOWN) then
                    let reqShift = (e.FVirt &&& FSHIFT) <> 0
                    let reqCtrl = (e.FVirt &&& FCONTROL) <> 0
                    let reqAlt = (e.FVirt &&& FALT) <> 0
                    if e.Key = vk && reqShift = shiftDown && reqCtrl = ctrlDown && reqAlt = altDown then
                        matched <- e.Cmd
                elif (not isVirt) && m.Message = WM_CHAR && e.Key = vk then
                    matched <- e.Cmd
                i <- i + 1
            if matched >= 0 then
                let wp = (1L <<< 16) ||| int64 (matched &&& 0xFFFF)
                let _ = sendMessage hwnd WM_COMMAND wp 0L
                true
            else false

// ---- Real Off-Heap Icon / Cursor / Image Engine (HICON / HCURSOR / HBITMAP) ----

let lookupIcon (hIcon: int64) : UserIcon option =
    ensureResInit ()
    if (hIcon &&& 0x000F0000L) = TagIcon then
        let slot = int (hIcon &&& 0xFFFFL)
        let gen = int ((hIcon >>> 20) &&& 0x7FFFL)
        if slot >= 0 && slot < MaxIcons then
            let entry = iconTable.[slot]
            if entry.Gen = gen then entry.Value else None
        else None
    else None

let private cloneHBitmapHandle (hbmp: int64) : int64 =
    if hbmp = 0L then 0L
    else
        match lookupObj hbmp with
        | Some (ObjBitmap bm) ->
            match cloneBitmapOffHeap bm with
            | Some cloned -> allocObj (ObjBitmap cloned)
            | None -> 0L
        | _ -> 0L

let private allocIconSlot (isIcon: bool) (hx: int) (hy: int) (w: int) (h: int) (maskH: int64) (colorH: int64) (isStock: bool) : int64 =
    ensureResInit ()
    let mutable i = 0
    let mutable found = -1
    while i < MaxIcons && found < 0 do
        if iconTable.[i].Value.IsNone then found <- i
        i <- i + 1
    if found < 0 then 0L
    else
        let slot = iconTable.[found]
        let handle = TagIcon ||| (int64 slot.Gen <<< 20) ||| int64 found
        slot.Value <- Some
            { Handle = handle
              IsIcon = isIcon
              HotspotX = hx
              HotspotY = hy
              Width = w
              Height = h
              MaskBmp = maskH
              ColorBmp = colorH
              IsStock = isStock }
        handle

/// Create a real off-heap icon/cursor from ICONINFO (Win64: 32 bytes).
let createIconIndirectCore (pIconInfo: int64) : int64 =
    if not (validRange pIconInfo 32L) then 0L
    else
        let fIcon = ptrRead32 pIconInfo <> 0
        let hx = ptrRead32 (pIconInfo + 4L)
        let hy = ptrRead32 (pIconInfo + 8L)
        let srcMask = ptrRead64 (pIconInfo + 16L)
        let srcColor = ptrRead64 (pIconInfo + 24L)
        if srcMask = 0L then 0L
        else
            let w, h =
                match lookupObj srcColor with
                | Some (ObjBitmap cb) -> cb.Width, cb.Height
                | _ ->
                    match lookupObj srcMask with
                    | Some (ObjBitmap mb) -> mb.Width, (if mb.Height >= 2 then mb.Height / 2 else mb.Height)
                    | _ -> 0, 0
            if w <= 0 || h <= 0 then 0L
            else
                let maskCopy = cloneHBitmapHandle srcMask
                let colorCopy = if srcColor <> 0L then cloneHBitmapHandle srcColor else 0L
                if maskCopy = 0L then
                    if colorCopy <> 0L then let _ = deleteObject colorCopy in ()
                    0L
                else
                    let handle = allocIconSlot fIcon hx hy w h maskCopy colorCopy false
                    if handle = 0L then
                        let _ = deleteObject maskCopy
                        if colorCopy <> 0L then let _ = deleteObject colorCopy in ()
                    handle

let private makeSimpleStockIcon (isIcon: bool) (w: int) (h: int) (accentColor: uint32) : int64 =
    match allocBitmapRecord w h 1 true false false, allocBitmapRecord w h 32 true true false with
    | Some maskBm, Some colorBm ->
        let bgra = colorRefToBgra accentColor
        for y = 0 to h - 1 do
            for x = 0 to w - 1 do
                let border = x = 0 || y = 0 || x = w - 1 || y = h - 1
                writePixelBgra colorBm x y (if border then 0xFF202020u else bgra)
        let mh = allocObj (ObjBitmap maskBm)
        let ch = allocObj (ObjBitmap colorBm)
        let handle = allocIconSlot isIcon (if isIcon then w / 2 else 0) (if isIcon then h / 2 else 0) w h mh ch true
        if handle = 0L then
            let _ = deleteObject mh
            let _ = deleteObject ch
            0L
        else handle
    | Some m, None -> releaseBitmapMemory m; 0L
    | None, Some c -> releaseBitmapMemory c; 0L
    | None, None -> 0L

let getIconInfoCore (hIcon: int64) (pIconInfo: int64) : bool =
    if not (validRange pIconInfo 32L) then false
    else
        match lookupIcon hIcon with
        | None ->
            // Handle legacy/OEM sentinel icon/cursor handles cleanly by synthesizing valid bitmaps
            if (hIcon &&& 0x000F0000L) = 0x00070000L || (hIcon &&& 0x000F0000L) = 0x00080000L then
                let isIcon = (hIcon &&& 0x000F0000L) = 0x00080000L
                match allocBitmapRecord 16 16 1 true false false, allocBitmapRecord 16 16 32 true true false with
                | Some mb, Some cb ->
                    let mh = allocObj (ObjBitmap mb)
                    let ch = allocObj (ObjBitmap cb)
                    ptrWrite32 pIconInfo (if isIcon then 1 else 0)
                    ptrWrite32 (pIconInfo + 4L) (if isIcon then 8 else 0)
                    ptrWrite32 (pIconInfo + 8L) (if isIcon then 8 else 0)
                    ptrWrite32 (pIconInfo + 12L) 0
                    ptrWrite64 (pIconInfo + 16L) mh
                    ptrWrite64 (pIconInfo + 24L) ch
                    true
                | Some m, None -> releaseBitmapMemory m; false
                | None, Some c -> releaseBitmapMemory c; false
                | None, None -> false
            else false
        | Some ic ->
            let maskCopy = cloneHBitmapHandle ic.MaskBmp
            let colorCopy = if ic.ColorBmp <> 0L then cloneHBitmapHandle ic.ColorBmp else 0L
            if maskCopy = 0L then
                if colorCopy <> 0L then let _ = deleteObject colorCopy in ()
                false
            else
                ptrWrite32 pIconInfo (if ic.IsIcon then 1 else 0)
                ptrWrite32 (pIconInfo + 4L) ic.HotspotX
                ptrWrite32 (pIconInfo + 8L) ic.HotspotY
                ptrWrite32 (pIconInfo + 12L) 0
                ptrWrite64 (pIconInfo + 16L) maskCopy
                ptrWrite64 (pIconInfo + 24L) colorCopy
                true

let destroyIconCore (hIcon: int64) : bool =
    match lookupIcon hIcon with
    | None ->
        // Legacy sentinel handles
        (hIcon &&& 0x000F0000L) = 0x00070000L || (hIcon &&& 0x000F0000L) = 0x00080000L
    | Some ic ->
        if ic.IsStock then true
        else
            if ic.MaskBmp <> 0L then
                let _ = deleteObject ic.MaskBmp
                ic.MaskBmp <- 0L
            if ic.ColorBmp <> 0L then
                let _ = deleteObject ic.ColorBmp
                ic.ColorBmp <- 0L
            let slot = int (hIcon &&& 0xFFFFL)
            iconTable.[slot].Value <- None
            iconTable.[slot].Gen <- if iconTable.[slot].Gen >= 32000 then 1 else iconTable.[slot].Gen + 1
            true

let copyIconCore (hIcon: int64) : int64 =
    match lookupIcon hIcon with
    | None ->
        if (hIcon &&& 0x000F0000L) = 0x00070000L then makeSimpleStockIcon false 16 16 0x00E0E0E0u
        elif (hIcon &&& 0x000F0000L) = 0x00080000L then makeSimpleStockIcon true 32 32 0x00D77800u
        else 0L
    | Some ic ->
        let maskCopy = cloneHBitmapHandle ic.MaskBmp
        let colorCopy = if ic.ColorBmp <> 0L then cloneHBitmapHandle ic.ColorBmp else 0L
        if maskCopy = 0L then
            if colorCopy <> 0L then let _ = deleteObject colorCopy in ()
            0L
        else
            let h = allocIconSlot ic.IsIcon ic.HotspotX ic.HotspotY ic.Width ic.Height maskCopy colorCopy false
            if h = 0L then
                let _ = deleteObject maskCopy
                if colorCopy <> 0L then let _ = deleteObject colorCopy in ()
            h

let private scaleBitmapOffHeap (src: GdiBitmap) (reqW: int) (reqH: int) : GdiBitmap option =
    let tw = if reqW > 0 then reqW else src.Width
    let th = if reqH > 0 then reqH else src.Height
    if tw = src.Width && th = src.Height then
        cloneBitmapOffHeap src
    else
        match allocBitmapRecord tw th src.Bpp src.TopDown src.IsDib false with
        | None -> None
        | Some dst ->
            if src.Palette.Length > 0 then
                let pal : uint32[] = Array.zeroCreate src.Palette.Length
                for i = 0 to src.Palette.Length - 1 do pal.[i] <- src.Palette.[i]
                dst.Palette <- pal
            for y = 0 to th - 1 do
                let sy = (y * src.Height) / th
                for x = 0 to tw - 1 do
                    let sx = (x * src.Width) / tw
                    let px = readPixelBgra src sx sy
                    writePixelBgra dst x y px
            Some dst

let copyImageCore (hImage: int64) (uType: int) (cx: int) (cy: int) (flags: uint32) : int64 =
    let res =
        if uType = IMAGE_BITMAP then
            match lookupObj hImage with
            | Some (ObjBitmap bm) ->
                match scaleBitmapOffHeap bm cx cy with
                | Some nb -> allocObj (ObjBitmap nb)
                | None -> 0L
            | _ -> 0L
        elif uType = IMAGE_ICON || uType = IMAGE_CURSOR then
            match lookupIcon hImage with
            | None -> copyIconCore hImage
            | Some ic ->
                let tw = if cx > 0 then cx else ic.Width
                let th = if cy > 0 then cy else ic.Height
                let maskH =
                    match lookupObj ic.MaskBmp with
                    | Some (ObjBitmap mb) ->
                        match scaleBitmapOffHeap mb tw (if ic.ColorBmp = 0L then th * 2 else th) with
                        | Some nm -> allocObj (ObjBitmap nm)
                        | None -> 0L
                    | _ -> 0L
                let colorH =
                    if ic.ColorBmp = 0L then 0L
                    else
                        match lookupObj ic.ColorBmp with
                        | Some (ObjBitmap cb) ->
                            match scaleBitmapOffHeap cb tw th with
                            | Some nc -> allocObj (ObjBitmap nc)
                            | None -> 0L
                        | _ -> 0L
                if maskH = 0L then
                    if colorH <> 0L then let _ = deleteObject colorH in ()
                    0L
                else
                    let h = allocIconSlot (uType = IMAGE_ICON) ic.HotspotX ic.HotspotY tw th maskH colorH false
                    if h = 0L then
                        let _ = deleteObject maskH
                        if colorH <> 0L then let _ = deleteObject colorH in ()
                    h
        else 0L
    if res <> 0L && (flags &&& LR_COPYDELETEORG) <> 0u then
        if uType = IMAGE_BITMAP then let _ = deleteObject hImage in ()
        else let _ = destroyIconCore hImage in ()
    res

let drawIconExCore (hdc: int64) (xLeft: int) (yTop: int) (hIcon: int64) (cxWidth: int) (cyWidth: int)
                   (hbrFlicker: int64) (diFlags: int) : bool =
    match lookupDC hdc with
    | None -> false
    | Some dc ->
        match getDCTargetBitmap dc with
        | None -> false
        | Some dstBm ->
            match lookupIcon hIcon with
            | None ->
                // Draw simple placeholder box for legacy OEM sentinel handles
                if (hIcon &&& 0x000F0000L) = 0x00080000L || (hIcon &&& 0x000F0000L) = 0x00070000L then
                    let w = if cxWidth > 0 then cxWidth else 16
                    let h = if cyWidth > 0 then cyWidth else 16
                    let dx, dy = lpToDp dc.State xLeft yTop
                    for py = 0 to h - 1 do
                        for px = 0 to w - 1 do
                            let tx = dx + px
                            let ty = dy + py
                            if tx >= 0 && ty >= 0 && tx < dstBm.Width && ty < dstBm.Height then
                                let col = if px = 0 || py = 0 || px = w - 1 || py = h - 1 then 0xFF303030u else 0xFFD0A040u
                                writePixelBgra dstBm tx ty col
                    true
                else false
            | Some ic ->
                let w = if cxWidth > 0 then cxWidth else ic.Width
                let h = if cyWidth > 0 then cyWidth else ic.Height
                if hbrFlicker <> 0L then
                    let _ = fillRectWithBrush hdc xLeft yTop (xLeft + w) (yTop + h) hbrFlicker
                    ()
                let dx, dy = lpToDp dc.State xLeft yTop
                let maskOpt = match lookupObj ic.MaskBmp with Some (ObjBitmap bm) -> Some bm | _ -> None
                let colorOpt = match lookupObj ic.ColorBmp with Some (ObjBitmap bm) -> Some bm | _ -> None
                let useMask = (diFlags &&& DI_MASK) <> 0
                let useImage = (diFlags &&& DI_IMAGE) <> 0
                // Detect whether 32-bpp color bitmap carries real per-pixel alpha
                let mutable hasAlpha = false
                match colorOpt with
                | Some cb when cb.Bpp = 32 ->
                    let mutable sy = 0
                    while sy < cb.Height && not hasAlpha do
                        let mutable sx = 0
                        while sx < cb.Width && not hasAlpha do
                            if ((readPixelBgra cb sx sy) >>> 24) <> 0u && ((readPixelBgra cb sx sy) >>> 24) <> 0xFFu then
                                hasAlpha <- true
                            sx <- sx + 1
                        sy <- sy + 1
                | _ -> ()
                for py = 0 to h - 1 do
                    let ty = dy + py
                    if ty >= 0 && ty < dstBm.Height then
                        for px = 0 to w - 1 do
                            let tx = dx + px
                            if tx >= 0 && tx < dstBm.Width then
                                match colorOpt with
                                | Some cb ->
                                    let sx = (px * cb.Width) / w
                                    let sy = (py * cb.Height) / h
                                    let srcPx = readPixelBgra cb sx sy
                                    let maskedOut =
                                        if useMask then
                                            match maskOpt with
                                            | Some mb ->
                                                let mx = (px * mb.Width) / w
                                                let my = (py * mb.Height) / h
                                                (readPixelBgra mb mx my &&& 0x00FFFFFFu) <> 0u
                                            | None -> false
                                        else false
                                    if useImage && not maskedOut then
                                        if hasAlpha then
                                            let sa = (srcPx >>> 24) &&& 0xFFu
                                            if sa = 255u then
                                                writePixelBgra dstBm tx ty srcPx
                                            elif sa > 0u then
                                                let dstPx = readPixelBgra dstBm tx ty
                                                let inv = 255u - sa
                                                let r = ((((srcPx >>> 16) &&& 0xFFu) * sa) + (((dstPx >>> 16) &&& 0xFFu) * inv)) / 255u
                                                let g = ((((srcPx >>> 8) &&& 0xFFu) * sa) + (((dstPx >>> 8) &&& 0xFFu) * inv)) / 255u
                                                let b = (((srcPx &&& 0xFFu) * sa) + ((dstPx &&& 0xFFu) * inv)) / 255u
                                                writePixelBgra dstBm tx ty (0xFF000000u ||| (r <<< 16) ||| (g <<< 8) ||| b)
                                        else
                                            writePixelBgra dstBm tx ty (srcPx ||| 0xFF000000u)
                                | None ->
                                    // Monochrome icon: top half of MaskBmp is AND mask, bottom half is XOR mask
                                    match maskOpt with
                                    | Some mb ->
                                        let mx = (px * mb.Width) / w
                                        let halfH = if mb.Height >= 2 then mb.Height / 2 else mb.Height
                                        let my = (py * halfH) / h
                                        let andBit = (readPixelBgra mb mx my &&& 0x00FFFFFFu) <> 0u
                                        let xorBit =
                                            if mb.Height >= halfH * 2 then
                                                (readPixelBgra mb mx (my + halfH) &&& 0x00FFFFFFu) <> 0u
                                            else false
                                        let cur = readPixelBgra dstBm tx ty
                                        let next =
                                            let a = if useMask && not andBit then 0xFF000000u else cur
                                            if useImage && xorBit then (((~~~a) &&& 0x00FFFFFFu) ||| 0xFF000000u) else a
                                        writePixelBgra dstBm tx ty next
                                    | None -> ()
                true

let drawStateWCore (hdc: int64) (hbrFore: int64) (qfnCallBack: int64) (lData: int64) (wData: int64)
                   (x: int) (y: int) (cx: int) (cy: int) (uFlags: int) : bool =
    let kind = uFlags &&& 0x0F
    if kind = DST_COMPLEX then
        if qfnCallBack <> 0L then
            callRaw6 qfnCallBack hdc lData wData (int64 cx) (int64 cy) 0L <> 0L
        else false
    elif kind = DST_TEXT || kind = DST_PREFIXTEXT then
        if lData = 0L then false
        else
            let chars =
                if wData > 0L then readWideExact lData (int wData)
                else readWideCodeUnits lData 4096
            let savedColor =
                match lookupDC hdc with
                | Some dc -> dc.State.TextColor
                | None -> 0u
            if (uFlags &&& DSS_DISABLED) <> 0 then
                match lookupDC hdc with
                | Some dc -> dc.State.TextColor <- sysColors.[17] // COLOR_GRAYTEXT
                | None -> ()
            let dtFlags = DT_LEFT ||| DT_TOP ||| DT_SINGLELINE ||| (if kind = DST_TEXT then DT_NOPREFIX else 0)
            let rc = { Left = x; Top = y; Right = x + (if cx > 0 then cx else 2048); Bottom = y + (if cy > 0 then cy else 64) }
            let _ = drawTextCore hdc chars rc dtFlags
            match lookupDC hdc with
            | Some dc -> dc.State.TextColor <- savedColor
            | None -> ()
            true
    elif kind = DST_ICON then
        drawIconExCore hdc x y lData cx cy 0L DI_NORMAL
    elif kind = DST_BITMAP then
        match lookupObj lData with
        | Some (ObjBitmap bm) ->
            let memDc = createCompatibleDC hdc
            if memDc = 0L then false
            else
                let old = selectObject memDc lData
                let bw = if cx > 0 then cx else bm.Width
                let bh = if cy > 0 then cy else bm.Height
                let ok = bitBlt hdc x y bw bh memDc 0 0 SRCCOPY
                let _ = selectObject memDc old
                let _ = deleteDC memDc
                ok
        | _ -> false
    else false

/// LoadBitmapW: supports OEM bitmaps (hInst = 0) and registered/PE RT_BITMAP DIB resources.
let loadBitmapWCore (hInst: int64) (lpBitmapName: int64) : int64 =
    if hInst = 0L then
        // OEM bitmap (OBM_*): create a small off-heap 16x16 bitmap
        match allocBitmapRecord 16 16 32 true true false with
        | Some bm ->
            for y = 0 to 15 do
                for x = 0 to 15 do
                    let px = if x = 0 || y = 0 || x = 15 || y = 15 then 0xFF404040u else 0xFFF0F0F0u
                    writePixelBgra bm x y px
            allocObj (ObjBitmap bm)
        | None -> 0L
    else
        match findResourceData hInst RT_BITMAP lpBitmapName true with
        | None -> 0L
        | Some (dibPtr, dibSize) ->
            if dibSize < 40 then 0L
            else
                let biSize = ptrRead32 dibPtr
                let w = ptrRead32 (dibPtr + 4L)
                let hRaw = ptrRead32 (dibPtr + 8L)
                let bpp = ptrRead16 (dibPtr + 14L)
                let topDown = hRaw < 0
                let h = if hRaw < 0 then -hRaw else hRaw
                if biSize < 40 || w <= 0 || h <= 0 then 0L
                else
                    match allocBitmapRecord w h 32 true true false with
                    | None -> 0L
                    | Some bm ->
                        let clrUsed = ptrRead32 (dibPtr + 32L)
                        let palEntries =
                            if bpp <= 8 then (if clrUsed > 0 then clrUsed else (1 <<< bpp))
                            else clrUsed
                        let palBase = dibPtr + int64 biSize
                        let srcBits = palBase + int64 palEntries * 4L
                        let srcStride = computeStride w bpp
                        if srcStride > 0 && int (srcBits - dibPtr) + srcStride * h <= dibSize then
                            for y = 0 to h - 1 do
                                let srcRow = if topDown then y else (h - 1 - y)
                                let rowAddr = srcBits + int64 srcRow * int64 srcStride
                                for x = 0 to w - 1 do
                                    let bgra =
                                        if bpp = 32 then ptrReadU32 (rowAddr + int64 x * 4L) ||| 0xFF000000u
                                        elif bpp = 24 then
                                            let p = rowAddr + int64 x * 3L
                                            0xFF000000u ||| (uint32 (ptrRead8 (p + 2L)) <<< 16) ||| (uint32 (ptrRead8 (p + 1L)) <<< 8) ||| uint32 (ptrRead8 p)
                                        elif bpp = 8 then
                                            let idx = ptrRead8 (rowAddr + int64 x)
                                            if idx < palEntries then ptrReadU32 (palBase + int64 idx * 4L) ||| 0xFF000000u
                                            else 0xFF000000u
                                        elif bpp = 4 then
                                            let b = ptrRead8 (rowAddr + int64 (x / 2))
                                            let idx = if (x &&& 1) = 0 then (b >>> 4) &&& 0xF else b &&& 0xF
                                            if idx < palEntries then ptrReadU32 (palBase + int64 idx * 4L) ||| 0xFF000000u
                                            else 0xFF000000u
                                        elif bpp = 1 then
                                            let b = ptrRead8 (rowAddr + int64 (x / 8))
                                            let idx = (b >>> (7 - (x &&& 7))) &&& 1
                                            if idx < palEntries then ptrReadU32 (palBase + int64 idx * 4L) ||| 0xFF000000u
                                            elif idx = 1 then 0xFFFFFFFFu else 0xFF000000u
                                        else 0xFF000000u
                                    writePixelBgra bm x y bgra
                        allocObj (ObjBitmap bm)

/// LoadStringW: supports both RT_STRING 16-string bundles (PE `.rsrc` & registered) and cchBufferMax==0!
let loadStringWCore (hInst: int64) (uID: int) (lpBuffer: int64) (cchBufferMax: int) : int =
    if lpBuffer = 0L || uID < 0 then 0
    else
        let blockId = (uID / 16) + 1
        let indexInBlock = uID % 16
        match findResourceData hInst RT_STRING (int64 blockId) true with
        | None ->
            if cchBufferMax > 0 && validRange lpBuffer 2L then ptrWrite16 lpBuffer 0
            0
        | Some (blockPtr, blockSize) ->
            let mutable pos = blockPtr
            let endPtr = blockPtr + int64 blockSize
            let mutable idx = 0
            let mutable foundPtr = 0L
            let mutable foundLen = 0
            while idx <= indexInBlock && pos + 2L <= endPtr do
                let slen = ptrRead16 pos
                pos <- pos + 2L
                if idx = indexInBlock then
                    foundPtr <- pos
                    foundLen <- slen
                pos <- pos + int64 slen * 2L
                idx <- idx + 1
            if foundPtr = 0L || foundLen <= 0 then
                if cchBufferMax > 0 && validRange lpBuffer 2L then ptrWrite16 lpBuffer 0
                0
            elif cchBufferMax = 0 then
                // Win32 special mode: write read-only pointer to string into *(LPCWSTR*)lpBuffer!
                if validRange lpBuffer 8L then ptrWrite64 lpBuffer foundPtr
                foundLen
            else
                let toCopy = if foundLen < cchBufferMax - 1 then foundLen else cchBufferMax - 1
                if validRange lpBuffer (int64 (toCopy + 1) * 2L) then
                    for i = 0 to toCopy - 1 do
                        ptrWrite16 (lpBuffer + int64 i * 2L) (ptrRead16 (foundPtr + int64 i * 2L))
                    ptrWrite16 (lpBuffer + int64 toCopy * 2L) 0
                    toCopy
                else 0

// ---- Dialog Engine (DLGTEMPLATE / DLGTEMPLATEEX + Modal/Modeless Loop) ----

let inline private align4 (p: int64) : int64 = (p + 3L) &&& (~~~3L)

let private readSzOrOrd (p: int64) : (int * int[] * int64) =
    let first = ptrRead16 p
    if first = 0 then
        0, Array.zeroCreate 0, p + 2L
    elif first = 0xFFFF then
        ptrRead16 (p + 2L), Array.zeroCreate 0, p + 4L
    else
        let chars = readWideCodeUnits p 256
        0, chars, p + int64 (chars.Length + 1) * 2L

let private resolveDlgItemClassAtom (ord: int) (name: int[]) : int =
    if ord <> 0 then
        let cname =
            if ord = 0x0080 then "BUTTON"
            elif ord = 0x0081 then "EDIT"
            elif ord = 0x0082 then "STATIC"
            elif ord = 0x0083 then "LISTBOX"
            elif ord = 0x0084 then "SCROLLBAR"
            elif ord = 0x0085 then "COMBOBOX"
            else "STATIC"
        match lookupClassByName (stringToCodeUnits cname) with
        | Some c -> c.Atom
        | None -> DialogClassAtom
    elif name.Length > 0 then
        match lookupClassByName name with
        | Some c -> c.Atom
        | None ->
            match lookupClassByName (stringToCodeUnits "STATIC") with
            | Some c -> c.Atom
            | None -> DialogClassAtom
    else
        match lookupClassByName (stringToCodeUnits "STATIC") with
        | Some c -> c.Atom
        | None -> DialogClassAtom

let mapDialogRectCore (hDlg: int64) (lprc: int64) : bool =
    if (lookupWindow hDlg).IsNone || not (validRange lprc 16L) then false
    else
        // Standard Win32 dialog base units for 8x16 system font: baseX=8, baseY=16
        let convX v = (v * 8 + (if v >= 0 then 2 else -2)) / 4
        let convY v = (v * 16 + (if v >= 0 then 4 else -4)) / 8
        ptrWrite32 lprc (convX (ptrRead32 lprc))
        ptrWrite32 (lprc + 4L) (convY (ptrRead32 (lprc + 4L)))
        ptrWrite32 (lprc + 8L) (convX (ptrRead32 (lprc + 8L)))
        ptrWrite32 (lprc + 12L) (convY (ptrRead32 (lprc + 12L)))
        true

let getNextDlgTabItemCore (hDlg: int64) (hCtl: int64) (bPrevious: bool) : int64 =
    let items : int64[] = Array.zeroCreate 64
    let mutable n = 0
    iterWindows (fun w ->
        if w.Parent = hDlg && w.Visible && w.Enabled && (w.Style &&& WS_TABSTOP) <> 0u && n < 64 then
            items.[n] <- w.Handle
            n <- n + 1
        true)
    if n = 0 then 0L
    elif hCtl = 0L then items.[if bPrevious then n - 1 else 0]
    else
        let mutable cur = -1
        for i = 0 to n - 1 do
            if items.[i] = hCtl then cur <- i
        if cur < 0 then items.[0]
        elif bPrevious then items.[(cur + n - 1) % n]
        else items.[(cur + 1) % n]

let getNextDlgGroupItemCore (hDlg: int64) (hCtl: int64) (bPrevious: bool) : int64 =
    let items : int64[] = Array.zeroCreate 64
    let mutable n = 0
    iterWindows (fun w ->
        if w.Parent = hDlg && w.Visible && w.Enabled && n < 64 then
            items.[n] <- w.Handle
            n <- n + 1
        true)
    if n = 0 then 0L
    elif hCtl = 0L then items.[if bPrevious then n - 1 else 0]
    else
        let mutable cur = -1
        for i = 0 to n - 1 do
            if items.[i] = hCtl then cur <- i
        if cur < 0 then items.[0]
        elif bPrevious then items.[(cur + n - 1) % n]
        else items.[(cur + 1) % n]

let isDialogMessageWCore (hDlg: int64) (m: QueuedMsg) : bool =
    match lookupWindow hDlg with
    | None -> false
    | Some _ ->
        let isDescendant =
            if m.Hwnd = hDlg then true
            else
                let mutable cur = m.Hwnd
                let mutable hit = false
                let mutable steps = 0
                while cur <> 0L && not hit && steps < 16 do
                    match lookupWindow cur with
                    | Some cw ->
                        if cw.Parent = hDlg then hit <- true
                        cur <- cw.Parent
                    | None -> cur <- 0L
                    steps <- steps + 1
                hit
        if not isDescendant then false
        elif m.Message = WM_KEYDOWN then
            let vk = int (m.WParam &&& 0xFFFFL)
            if vk = VK_TAB then
                let shift = (getKeyStateScoped VK_SHIFT &&& 0x8000) <> 0
                let nextCtl = getNextDlgTabItemCore hDlg focusHwnd shift
                if nextCtl <> 0L then let _ = setFocusWindow nextCtl in ()
                true
            elif vk = VK_ESCAPE then
                let _ = sendMessage hDlg WM_COMMAND (int64 IDCANCEL) 0L
                true
            elif vk = VK_RETURN then
                let _ = sendMessage hDlg WM_COMMAND (int64 IDOK) 0L
                true
            else
                let _ = translateMessage m
                let _ = dispatchMessage m
                true
        else
            let _ = translateMessage m
            let _ = dispatchMessage m
            true

/// Create a dialog + child controls from an in-memory binary DLGTEMPLATE or DLGTEMPLATEEX!
let createDialogIndirectParamCore (hInst: int64) (lpTemplate: int64) (hwndParent: int64)
                                  (dlgProc: int64) (dwInitParam: int64) (isUnicode: bool) : int64 =
    ensureResInit ()
    if lpTemplate = 0L || not (validRange lpTemplate 18L) then 0L
    else
        let w0 = ptrRead16 lpTemplate
        let w1 = ptrRead16 (lpTemplate + 2L)
        let isEx = (w0 = 1 && w1 = 0xFFFF)
        let mutable style = 0u
        let mutable exStyle = 0u
        let mutable itemCount = 0
        let mutable dx = 0
        let mutable dy = 0
        let mutable dcx = 0
        let mutable dcy = 0
        let mutable p = lpTemplate
        if isEx then
            exStyle <- ptrReadU32 (lpTemplate + 8L)
            style <- ptrReadU32 (lpTemplate + 12L)
            itemCount <- ptrRead16 (lpTemplate + 16L)
            dx <- ptrReadI16 (lpTemplate + 18L)
            dy <- ptrReadI16 (lpTemplate + 20L)
            dcx <- ptrReadI16 (lpTemplate + 22L)
            dcy <- ptrReadI16 (lpTemplate + 24L)
            p <- lpTemplate + 26L
        else
            style <- ptrReadU32 lpTemplate
            exStyle <- ptrReadU32 (lpTemplate + 4L)
            itemCount <- ptrRead16 (lpTemplate + 8L)
            dx <- ptrReadI16 (lpTemplate + 10L)
            dy <- ptrReadI16 (lpTemplate + 12L)
            dcx <- ptrReadI16 (lpTemplate + 14L)
            dcy <- ptrReadI16 (lpTemplate + 16L)
            p <- lpTemplate + 18L
        // Menu, Class, Title
        let _menuOrd, _menuName, p1 = readSzOrOrd p
        let clsOrd, clsName, p2 = readSzOrOrd p1
        let _titleOrd, titleChars, p3 = readSzOrOrd p2
        p <- p3
        // Optional font block when DS_SETFONT (0x40) or DS_SHELLFONT (0x48) is set
        if (style &&& (DS_SETFONT ||| DS_FIXEDSYS)) = DS_SETFONT || (style &&& 0x48u) = 0x48u then
            if isEx then
                p <- p + 6L // pointsize(2) + weight(2) + italic(1) + charset(1)
            else
                p <- p + 2L // pointsize(2)
            let face = readWideCodeUnits p 64
            p <- p + int64 (face.Length + 1) * 2L
        let dlgClassAtom =
            if clsName.Length > 0 then
                match lookupClassByName clsName with
                | Some c -> c.Atom
                | None -> DialogClassAtom
            elif clsOrd <> 0 then
                match lookupClassByAtom clsOrd with
                | Some c -> c.Atom
                | None -> DialogClassAtom
            else DialogClassAtom
        // Convert DLUs -> pixels (baseX=8, baseY=16)
        let px = (dx * 8) / 4
        let py = (dy * 16) / 8
        let pcx = let v = (dcx * 8) / 4 in if v < 16 then 240 else v
        let pcy = let v = (dcy * 16) / 8 in if v < 16 then 160 else v
        // Defer WS_VISIBLE until after WM_INITDIALOG (exact Win32 behavior!)
        let wantVisible = (style &&& WS_VISIBLE) <> 0u
        let initStyle = style &&& (~~~WS_VISIBLE)
        let hDlg = createWindow exStyle dlgClassAtom titleChars initStyle px py pcx pcy hwndParent 0L hInst 0L isUnicode
        if hDlg = 0L then 0L
        else
            match lookupWindow hDlg with
            | None -> 0L
            | Some dlgWnd ->
                dlgWnd.IsDialog <- true
                dlgWnd.DlgProc <- dlgProc
                if dlgWnd.ExtraLongs.Length >= 2 then
                    dlgWnd.ExtraLongs.[1] <- dlgProc // DWLP_DLGPROC
                // Create all dialog item child controls!
                let mutable firstTab = 0L
                let mutable idx = 0
                while idx < itemCount do
                    p <- align4 p
                    let mutable cStyle = 0u
                    let mutable cExStyle = 0u
                    let mutable cx0 = 0
                    let mutable cy0 = 0
                    let mutable cw0 = 0
                    let mutable ch0 = 0
                    let mutable cid = 0L
                    if isEx then
                        cExStyle <- ptrReadU32 (p + 4L)
                        cStyle <- ptrReadU32 (p + 8L)
                        cx0 <- ptrReadI16 (p + 12L)
                        cy0 <- ptrReadI16 (p + 14L)
                        cw0 <- ptrReadI16 (p + 16L)
                        ch0 <- ptrReadI16 (p + 18L)
                        cid <- int64 (ptrRead32 (p + 20L))
                        p <- p + 24L
                    else
                        cStyle <- ptrReadU32 p
                        cExStyle <- ptrReadU32 (p + 4L)
                        cx0 <- ptrReadI16 (p + 8L)
                        cy0 <- ptrReadI16 (p + 10L)
                        cw0 <- ptrReadI16 (p + 12L)
                        ch0 <- ptrReadI16 (p + 14L)
                        cid <- int64 (ptrRead16 (p + 16L))
                        p <- p + 18L
                    let iClsOrd, iClsName, q1 = readSzOrOrd p
                    let _iTitleOrd, iTitleChars, q2 = readSzOrOrd q1
                    let extraBytes = ptrRead16 q2
                    p <- q2 + 2L + int64 extraBytes
                    let itemAtom = resolveDlgItemClassAtom iClsOrd iClsName
                    let ix = (cx0 * 8) / 4
                    let iy = (cy0 * 16) / 8
                    let iw = let v = (cw0 * 8) / 4 in if v < 4 then 4 else v
                    let ih = let v = (ch0 * 16) / 8 in if v < 4 then 4 else v
                    let childStyle = cStyle ||| WS_CHILD
                    let hChild = createWindow cExStyle itemAtom iTitleChars childStyle ix iy iw ih hDlg cid hInst 0L isUnicode
                    if hChild <> 0L && firstTab = 0L && (cStyle &&& WS_TABSTOP) <> 0u then
                        firstTab <- hChild
                    idx <- idx + 1
                // Dispatch WM_INITDIALOG
                let initRes = sendMessage hDlg WM_INITDIALOG firstTab dwInitParam
                if not dlgWnd.DlgEnded && (lookupWindow hDlg).IsSome then
                    if initRes <> 0L && firstTab <> 0L then
                        let _ = setFocusWindow firstTab
                        ()
                    if wantVisible then
                        let _ = showWindow hDlg SW_SHOWNORMAL
                        ()
                hDlg

let dialogBoxIndirectParamCore (hInst: int64) (lpTemplate: int64) (hwndParent: int64)
                               (dlgProc: int64) (dwInitParam: int64) (isUnicode: bool) : int64 =
    let hDlg = createDialogIndirectParamCore hInst lpTemplate hwndParent dlgProc dwInitParam isUnicode
    if hDlg = 0L then -1L
    else
        match lookupWindow hDlg with
        | None -> -1L
        | Some dlgWnd ->
            let parentWasEnabled =
                match lookupWindow hwndParent with
                | Some pw ->
                    let prev = pw.Enabled
                    pw.Enabled <- false
                    prev
                | None -> false
            dlgWnd.InModalLoop <- true
            // Initial composite & present so the real Win32 dialog + controls appear immediately!
            match compositeTopLevelHook with
            | Some fn -> fn hDlg
            | None -> ()
            let mutable steps = 0
            let maxSteps = if idlePumpCallback <> 0L then 0x7FFFFFFF else 4096
            while not dlgWnd.DlgEnded && (lookupWindow hDlg).IsSome && steps < maxSteps do
                match peekMessage 0L 0 0 PM_REMOVE with
                | None ->
                    if idlePumpCallback <> 0L then
                        match compositeTopLevelHook with
                        | Some fn -> fn hDlg
                        | None -> ()
                        let keepGoing = callRaw2 idlePumpCallback 0L 0L
                        if keepGoing = 0L then steps <- maxSteps
                    else
                        // Headless non-interactive safety: exit loop cleanly if queue drained
                        steps <- maxSteps
                | Some m ->
                    if m.Message = WM_QUIT then
                        setQuitFlag m.WParam
                        steps <- maxSteps
                    else
                        let _ = isDialogMessageWCore hDlg m
                        steps <- steps + 1
            let result = dlgWnd.DlgResult
            dlgWnd.InModalLoop <- false
            if (lookupWindow hDlg).IsSome then
                let _ = destroyWindow hDlg
                ()
            if parentWasEnabled then
                match lookupWindow hwndParent with
                | Some pw -> pw.Enabled <- true
                | None -> ()
            result

let createDialogParamCore (hInst: int64) (lpTemplateName: int64) (hwndParent: int64)
                          (dlgProc: int64) (dwInitParam: int64) (isUnicode: bool) : int64 =
    match findResourceData hInst RT_DIALOG lpTemplateName isUnicode with
    | None -> 0L
    | Some (tplPtr, _) ->
        createDialogIndirectParamCore hInst tplPtr hwndParent dlgProc dwInitParam isUnicode

let dialogBoxParamCore (hInst: int64) (lpTemplateName: int64) (hwndParent: int64)
                       (dlgProc: int64) (dwInitParam: int64) (isUnicode: bool) : int64 =
    match findResourceData hInst RT_DIALOG lpTemplateName isUnicode with
    | None -> -1L
    | Some (tplPtr, _) ->
        dialogBoxIndirectParamCore hInst tplPtr hwndParent dlgProc dwInitParam isUnicode

// ---- ScrollBarInfo, KeyNameText, DragDetect, System Timers ----

let getScrollBarInfoCore (hwnd: int64) (idObject: int) (psbi: int64) : bool =
    if not (validRange psbi 60L) then false
    elif ptrRead32 psbi <> 60 then false
    else
        match lookupWindow hwnd with
        | None -> false
        | Some w ->
            let sb = if idObject = OBJID_HSCROLL then w.HScroll else w.VScroll
            let isHorz = (idObject = OBJID_HSCROLL)
            let cx = w.X + w.ClientOffsetX
            let cy = w.Y + w.ClientOffsetY
            if isHorz then
                ptrWrite32 (psbi + 4L) cx
                ptrWrite32 (psbi + 8L) (cy + w.ClientHeight)
                ptrWrite32 (psbi + 12L) (cx + w.ClientWidth)
                ptrWrite32 (psbi + 16L) (cy + w.ClientHeight + 16)
            else
                ptrWrite32 (psbi + 4L) (cx + w.ClientWidth)
                ptrWrite32 (psbi + 8L) cy
                ptrWrite32 (psbi + 12L) (cx + w.ClientWidth + 16)
                ptrWrite32 (psbi + 16L) (cy + w.ClientHeight)
            ptrWrite32 (psbi + 20L) 16
            let span = let s = sb.Max - sb.Min in if s > 0 then s else 1
            let trackLen = let l = (if isHorz then w.ClientWidth else w.ClientHeight) - 32 in if l > 16 then l else 16
            let thumbTop = 16 + ((sb.Pos - sb.Min) * trackLen) / span
            let thumbSize = if sb.Page > 0 then max 12 ((sb.Page * trackLen) / span) else 16
            ptrWrite32 (psbi + 24L) thumbTop
            ptrWrite32 (psbi + 28L) (thumbTop + thumbSize)
            ptrWrite32 (psbi + 32L) 0
            let st0 = if sb.Visible then 0u else STATE_SYSTEM_INVISIBLE
            for i = 0 to 5 do
                ptrWriteU32 (psbi + 36L + int64 i * 4L) (if i = 0 then st0 else 0u)
            true

let getKeyNameTextWCore (lParam: int64) (lpString: int64) (cchSize: int) : int =
    if cchSize <= 0 || not (validRange lpString (int64 cchSize * 2L)) then 0
    else
        let sc = int ((lParam >>> 16) &&& 0xFFL)
        let ext = (lParam &&& (1L <<< 24)) <> 0L
        let name =
            if ext then
                match sc with
                | 0x48 -> "Up"
                | 0x50 -> "Down"
                | 0x4B -> "Left"
                | 0x4D -> "Right"
                | 0x47 -> "Home"
                | 0x4F -> "End"
                | 0x49 -> "Page Up"
                | 0x51 -> "Page Down"
                | 0x52 -> "Insert"
                | 0x53 -> "Delete"
                | 0x1D -> "Right Ctrl"
                | 0x38 -> "Right Alt"
                | _ -> "Key"
            else
                match sc with
                | 0x01 -> "Esc"
                | 0x02 -> "1" | 0x03 -> "2" | 0x04 -> "3" | 0x05 -> "4" | 0x06 -> "5"
                | 0x07 -> "6" | 0x08 -> "7" | 0x09 -> "8" | 0x0A -> "9" | 0x0B -> "0"
                | 0x0C -> "-" | 0x0D -> "=" | 0x0E -> "Backspace" | 0x0F -> "Tab"
                | 0x10 -> "Q" | 0x11 -> "W" | 0x12 -> "E" | 0x13 -> "R" | 0x14 -> "T"
                | 0x15 -> "Y" | 0x16 -> "U" | 0x17 -> "I" | 0x18 -> "O" | 0x19 -> "P"
                | 0x1C -> "Enter" | 0x1D -> "Ctrl"
                | 0x1E -> "A" | 0x1F -> "S" | 0x20 -> "D" | 0x21 -> "F" | 0x22 -> "G"
                | 0x23 -> "H" | 0x24 -> "J" | 0x25 -> "K" | 0x26 -> "L"
                | 0x2A -> "Shift" | 0x2C -> "Z" | 0x2D -> "X" | 0x2E -> "C" | 0x2F -> "V"
                | 0x30 -> "B" | 0x31 -> "N" | 0x32 -> "M" | 0x36 -> "Right Shift"
                | 0x38 -> "Alt" | 0x39 -> "Space" | 0x3A -> "Caps Lock"
                | 0x3B -> "F1" | 0x3C -> "F2" | 0x3D -> "F3" | 0x3E -> "F4"
                | 0x3F -> "F5" | 0x40 -> "F6" | 0x41 -> "F7" | 0x42 -> "F8"
                | 0x43 -> "F9" | 0x44 -> "F10" | 0x57 -> "F11" | 0x58 -> "F12"
                | _ -> "Key"
        let chars = stringToCodeUnits name
        writeWideFixed lpString chars cchSize
        if chars.Length < cchSize - 1 then chars.Length else cchSize - 1

let dragDetectCore (hwnd: int64) (ptPacked: int64) : bool =
    match lookupWindow hwnd with
    | None -> false
    | Some _ ->
        let sx = int (int32 (ptPacked &&& 0xFFFFFFFFL))
        let sy = int (int32 ((ptPacked >>> 32) &&& 0xFFFFFFFFL))
        let dx = let d = cursorX - sx in if d < 0 then -d else d
        let dy = let d = cursorY - sy in if d < 0 then -d else d
        (dx >= 4 || dy >= 4) && ((getKeyStateScoped 0x01 &&& 0x8000) <> 0)

[<Literal>]
let private SysTimerTag = 0x4000000000000000L

let setSystemTimerCore (hwnd: int64) (id: int64) (elapse: int64) (cb: int64) : int64 =
    let tagged = setTimer hwnd (id ||| SysTimerTag) elapse cb
    if tagged = 0L then 0L else (tagged &&& (~~~SysTimerTag))

let killSystemTimerCore (hwnd: int64) (id: int64) : bool =
    killTimer hwnd (id ||| SysTimerTag)

// ---- Pure-F# Win64 wsprintfA/W & wvsprintfA/W Formatter ----

[<Literal>]
let private MaxWsprintfChars = 1024

let private formatUnsigned (v: uint64) (radix: uint64) (upper: bool) (buf: int[]) : int =
    if v = 0UL then
        buf.[0] <- int '0'
        1
    else
        let mutable n = v
        let mutable len = 0
        while n > 0UL && len < buf.Length do
            let d = int (n % radix)
            buf.[len] <-
                if d < 10 then int '0' + d
                elif upper then int 'A' + (d - 10)
                else int 'a' + (d - 10)
            n <- n / radix
            len <- len + 1
        // Reverse in place
        let mutable lo = 0
        let mutable hi = len - 1
        while lo < hi do
            let t = buf.[lo]
            buf.[lo] <- buf.[hi]
            buf.[hi] <- t
            lo <- lo + 1
            hi <- hi - 1
        len

/// Unified pure-F# formatter powering wsprintfA, wsprintfW, wvsprintfA, and wvsprintfW!
/// `getArg idx` fetches the idx-th 64-bit variadic argument (from either fixed register/stack
/// array or Win64 `va_list` pointer). Capped at 1024 chars + NUL per Win32 wsprintf spec.
let formatPrintfCore (lpOut: int64) (lpFmt: int64) (wide: bool) (getArg: int -> int64) : int =
    if lpOut = 0L || lpFmt = 0L then 0
    else
        let outBuf : int[] = Array.zeroCreate MaxWsprintfChars
        let numBuf : int[] = Array.zeroCreate 32
        let mutable outLen = 0
        let emit (ch: int) =
            if outLen < MaxWsprintfChars then
                outBuf.[outLen] <- ch
                outLen <- outLen + 1
        let emitRepeat (ch: int) (count: int) =
            let mutable k = 0
            while k < count && outLen < MaxWsprintfChars do
                outBuf.[outLen] <- ch
                outLen <- outLen + 1
                k <- k + 1
        let fmtChars = if wide then readWideCodeUnits lpFmt 4096 else readAnsiCodeUnits lpFmt 4096
        let mutable fi = 0
        let mutable argIdx = 0
        let nextArg () =
            let v = getArg argIdx
            argIdx <- argIdx + 1
            v
        while fi < fmtChars.Length && outLen < MaxWsprintfChars do
            let c = fmtChars.[fi]
            if c <> int '%' then
                emit c
                fi <- fi + 1
            else
                fi <- fi + 1
                if fi >= fmtChars.Length then ()
                elif fmtChars.[fi] = int '%' then
                    emit (int '%')
                    fi <- fi + 1
                else
                    // 1. Parse flags: -, 0, +, ' ', #
                    let mutable leftAlign = false
                    let mutable zeroPad = false
                    let mutable plusSign = false
                    let mutable spaceSign = false
                    let mutable altForm = false
                    let mutable parsingFlags = true
                    while fi < fmtChars.Length && parsingFlags do
                        let fc = fmtChars.[fi]
                        if fc = int '-' then leftAlign <- true; fi <- fi + 1
                        elif fc = int '0' then zeroPad <- true; fi <- fi + 1
                        elif fc = int '+' then plusSign <- true; fi <- fi + 1
                        elif fc = int ' ' then spaceSign <- true; fi <- fi + 1
                        elif fc = int '#' then altForm <- true; fi <- fi + 1
                        else parsingFlags <- false
                    // 2. Width
                    let mutable width = 0
                    if fi < fmtChars.Length && fmtChars.[fi] = int '*' then
                        width <- int (nextArg ())
                        if width < 0 then leftAlign <- true; width <- -width
                        fi <- fi + 1
                    else
                        while fi < fmtChars.Length && fmtChars.[fi] >= int '0' && fmtChars.[fi] <= int '9' do
                            width <- width * 10 + (fmtChars.[fi] - int '0')
                            fi <- fi + 1
                    // 3. Precision
                    let mutable hasPrec = false
                    let mutable prec = 0
                    if fi < fmtChars.Length && fmtChars.[fi] = int '.' then
                        hasPrec <- true
                        fi <- fi + 1
                        if fi < fmtChars.Length && fmtChars.[fi] = int '*' then
                            prec <- int (nextArg ())
                            if prec < 0 then hasPrec <- false; prec <- 0
                            fi <- fi + 1
                        else
                            while fi < fmtChars.Length && fmtChars.[fi] >= int '0' && fmtChars.[fi] <= int '9' do
                                prec <- prec * 10 + (fmtChars.[fi] - int '0')
                                fi <- fi + 1
                    // 4. Length prefix: h, l, ll, w, I, I32, I64
                    let mutable lenKind = 0 // 0=default, 1=short(h), 2=long(l/w), 3=i64(ll/I64/I)
                    if fi < fmtChars.Length then
                        let lc = fmtChars.[fi]
                        if lc = int 'h' then lenKind <- 1; fi <- fi + 1
                        elif lc = int 'w' then lenKind <- 2; fi <- fi + 1
                        elif lc = int 'l' then
                            fi <- fi + 1
                            if fi < fmtChars.Length && fmtChars.[fi] = int 'l' then
                                lenKind <- 3; fi <- fi + 1
                            else lenKind <- 2
                        elif lc = int 'I' then
                            fi <- fi + 1
                            if fi + 1 < fmtChars.Length && fmtChars.[fi] = int '6' && fmtChars.[fi + 1] = int '4' then
                                lenKind <- 3; fi <- fi + 2
                            elif fi + 1 < fmtChars.Length && fmtChars.[fi] = int '3' && fmtChars.[fi + 1] = int '2' then
                                lenKind <- 0; fi <- fi + 2
                            else
                                lenKind <- 3 // Win64 %Id/%Iu/%Ix = 64-bit size_t/ptrdiff_t
                    // 5. Conversion specifier
                    if fi < fmtChars.Length then
                        let spec = fmtChars.[fi]
                        fi <- fi + 1
                        if spec = int 'd' || spec = int 'i' then
                            let raw = nextArg ()
                            let sval =
                                if lenKind = 3 then raw
                                elif lenKind = 1 then int64 (int16 raw)
                                else int64 (int32 raw)
                            let isNeg = sval < 0L
                            let mag = if isNeg then (0UL - uint64 sval) else uint64 sval
                            let dLen = formatUnsigned mag 10UL false numBuf
                            let signCh = if isNeg then int '-' elif plusSign then int '+' elif spaceSign then int ' ' else 0
                            let signW = if signCh <> 0 then 1 else 0
                            let precZeros = if hasPrec && prec > dLen then prec - dLen else 0
                            let total = signW + precZeros + dLen
                            let pad = if width > total then width - total else 0
                            if not leftAlign && (not zeroPad || hasPrec) then emitRepeat (int ' ') pad
                            if signCh <> 0 then emit signCh
                            if not leftAlign && zeroPad && not hasPrec then emitRepeat (int '0') pad
                            emitRepeat (int '0') precZeros
                            for k = 0 to dLen - 1 do emit numBuf.[k]
                            if leftAlign then emitRepeat (int ' ') pad
                        elif spec = int 'u' || spec = int 'x' || spec = int 'X' || spec = int 'p' then
                            let raw = nextArg ()
                            let isPtr = (spec = int 'p')
                            let uval =
                                if isPtr || lenKind = 3 then uint64 raw
                                elif lenKind = 1 then uint64 (uint16 raw)
                                else uint64 (uint32 raw)
                            let radix = if spec = int 'u' then 10UL else 16UL
                            let upper = (spec = int 'X' || isPtr)
                            let dLen = formatUnsigned uval radix upper numBuf
                            let effPrec = if isPtr && not hasPrec then 16 else prec
                            let effHasPrec = isPtr || hasPrec
                            let prefixLen = if altForm && not isPtr && spec <> int 'u' && uval <> 0UL then 2 else 0
                            let precZeros = if effHasPrec && effPrec > dLen then effPrec - dLen else 0
                            let total = prefixLen + precZeros + dLen
                            let pad = if width > total then width - total else 0
                            if not leftAlign && (not zeroPad || effHasPrec) then emitRepeat (int ' ') pad
                            if prefixLen = 2 then
                                emit (int '0')
                                emit (if upper then int 'X' else int 'x')
                            if not leftAlign && zeroPad && not effHasPrec then emitRepeat (int '0') pad
                            emitRepeat (int '0') precZeros
                            for k = 0 to dLen - 1 do emit numBuf.[k]
                            if leftAlign then emitRepeat (int ' ') pad
                        elif spec = int 'c' || spec = int 'C' then
                            let raw = int (nextArg () &&& 0xFFFFL)
                            let ch = if (spec = int 'c' && not wide && lenKind <> 2) || (spec = int 'C' && wide) || lenKind = 1 then raw &&& 0xFF else raw
                            let pad = if width > 1 then width - 1 else 0
                            if not leftAlign then emitRepeat (int ' ') pad
                            emit ch
                            if leftAlign then emitRepeat (int ' ') pad
                        elif spec = int 's' || spec = int 'S' then
                            let strPtr = nextArg ()
                            let srcWide =
                                if lenKind = 1 then false
                                elif lenKind = 2 then true
                                elif spec = int 'S' then not wide
                                else wide
                            let chars =
                                if strPtr = 0L then stringToCodeUnits "(null)"
                                elif srcWide then readWideCodeUnits strPtr MaxWsprintfChars
                                else readAnsiCodeUnits strPtr MaxWsprintfChars
                            let sLen = if hasPrec && prec < chars.Length then prec else chars.Length
                            let pad = if width > sLen then width - sLen else 0
                            if not leftAlign then emitRepeat (int ' ') pad
                            for k = 0 to sLen - 1 do emit chars.[k]
                            if leftAlign then emitRepeat (int ' ') pad
                        else
                            emit (int '%')
                            emit spec
        // Write NUL-terminated result to caller buffer
        if wide then
            for i = 0 to outLen - 1 do
                ptrWrite16 (lpOut + int64 i * 2L) outBuf.[i]
            ptrWrite16 (lpOut + int64 outLen * 2L) 0
        else
            for i = 0 to outLen - 1 do
                let ch = outBuf.[i]
                ptrWrite8 (lpOut + int64 i) (if ch < 256 then ch else int '?')
            ptrWrite8 (lpOut + int64 outLen) 0
        outLen
