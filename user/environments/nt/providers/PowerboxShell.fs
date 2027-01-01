/// Pure-F# Powerbox `comdlg32.dll` + Modern Vista/Win10 Shell COM & Core (`shell32`)
/// for RBT-OS `rbt_nt.dll`, replacing `dialogs.c` (1,135 LOC) + `rbtcap.c` (1,588 LOC).
///
/// Architectural guarantees:
/// 1. 100% pure F# compiled directly by pinned `rbtc` into `rbt_nt.dll` (zero C shims).
/// 2. Capability cure by construction: `GetOpenFileNameW`/`GetSaveFileNameW` reject
///    `OFN_ENABLEHOOK`, `OFN_ENABLETEMPLATE`, and `OFN_ENABLETEMPLATEHANDLE` outright.
/// 3. Abstract `IPowerboxBroker` interface wired to RBT-OS `PowerboxService` / grant store
///    or deterministic host mock for tests; every approved selection automatically authorizes
///    only that exact path in `Wic.grantWicFilePath`.
/// 4. Modern Vista/Win10 COM `IFileOpenDialog` / `IFileSaveDialog` / `IShellItem` with real
///    Win64 vtables, refcounting, and IID checks.
/// 5. Isolated per-profile `SHGetKnownFolderPath`, exact Win32 `CommandLineToArgvW`, and
///    exact-grant `ShellExecuteW` / `ShellExecuteExW` following `ShellActivation`.
module Rbt.Nt.PowerboxShell

open System
open System.Runtime.InteropServices
open Rbt.Nt.NativeMem
open Rbt.Nt.Wic

// ---- Win32 / COM Constants & GUIDs ------------------------------------------

let [<Literal>] OFN_ALLOWMULTISELECT      = 0x00000200u
let [<Literal>] OFN_ENABLEHOOK            = 0x00000020u
let [<Literal>] OFN_ENABLETEMPLATE        = 0x00000040u
let [<Literal>] OFN_ENABLETEMPLATEHANDLE  = 0x00000080u

let [<Literal>] CDERR_STRUCTSIZE          = 0x0001
let [<Literal>] CDERR_INITIALIZATION      = 0x0002
let [<Literal>] CDERR_NOTEMPLATE          = 0x0003
let [<Literal>] CDERR_NOHOOK              = 0x000B
let [<Literal>] CDERR_DIALOGFAILURE       = 0xFFFF
let [<Literal>] FNERR_INVALIDFILENAME     = 0x3002
let [<Literal>] FNERR_BUFFERTOOSMALL      = 0x3003

let [<Literal>] SIGDN_NORMALDISPLAY              = 0x00000000
let [<Literal>] SIGDN_DESKTOPABSOLUTEPARSING     = -2147352576 // 0x80028000
let [<Literal>] SIGDN_FILESYSPATH                = -2147155968 // 0x80058000

let [<Literal>] SE_ERR_ACCESSDENIED       = 5L
let [<Literal>] SE_OK_HINSTANCE           = 33L
let [<Literal>] ERROR_ACCESS_DENIED       = 5L
let [<Literal>] ERROR_INVALID_PARAMETER   = 87L
let [<Literal>] SEE_MASK_FLAG_NO_UI       = 0x400L

// CLSIDs & IIDs (exact matches from shobjidl.h)
let CLSID_FileOpenDialog = makeGuid 0xdc1c5a9cu 0xe88aus 0x4ddeus 0xa5uy 0xa1uy 0x60uy 0xf8uy 0x2auy 0x20uy 0xaeuy 0xf7uy
let CLSID_FileSaveDialog = makeGuid 0xc0b4e2f3u 0xba21us 0x4773us 0x8duy 0xbauy 0x33uy 0x5euy 0xc9uy 0x46uy 0xebuy 0x8buy
let IID_IModalWindow     = makeGuid 0xb4db1657u 0x70d7us 0x485eus 0x8euy 0x3euy 0x6fuy 0xcbuy 0x5auy 0x5cuy 0x18uy 0x02uy
let IID_IFileDialog      = makeGuid 0x42f85136u 0xdb7eus 0x439cus 0x85uy 0xf1uy 0xe4uy 0x07uy 0x5duy 0x13uy 0x5fuy 0xc8uy
let IID_IFileOpenDialog  = makeGuid 0xd57c7288u 0xd4adus 0x4768us 0xbeuy 0x02uy 0x9duy 0x96uy 0x95uy 0x32uy 0xd9uy 0x60uy
let IID_IFileSaveDialog  = makeGuid 0x84bccd23u 0x5fdeus 0x4cdbus 0xaeuy 0xa4uy 0xafuy 0x64uy 0xb8uy 0x3duy 0x78uy 0xabuy
let IID_IShellItem       = makeGuid 0x43826d1eu 0xe718us 0x42eeus 0xbcuy 0x55uy 0xa1uy 0xe2uy 0x61uy 0xc3uy 0x7buy 0xfeuy

// Known Folder GUIDs (exact matches from knownfolders.h + RBT FOLDERID_Temp)
let FOLDERID_Documents      = makeGuid 0xfdd39ad0u 0x238fus 0x46afus 0xaduy 0xb4uy 0x6cuy 0x85uy 0x48uy 0x03uy 0x69uy 0xc7uy
let FOLDERID_Downloads      = makeGuid 0x374de290u 0x123fus 0x4565us 0x91uy 0x64uy 0x39uy 0xc4uy 0x92uy 0x5euy 0x46uy 0x7buy
let FOLDERID_LocalAppData   = makeGuid 0xf1b32785u 0x6fbaus 0x4fcfus 0x9duy 0x55uy 0x7buy 0x8euy 0x7fuy 0x15uy 0x70uy 0x91uy
let FOLDERID_RoamingAppData = makeGuid 0x3eb685dbu 0x65f9us 0x4cf6us 0xa0uy 0x3auy 0xe3uy 0xefuy 0x65uy 0x72uy 0x9fuy 0x3duy
let FOLDERID_Desktop        = makeGuid 0xb4bfcc3au 0xdb2cus 0x424cus 0xb0uy 0x29uy 0x7fuy 0xe9uy 0x9auy 0x87uy 0xc6uy 0x41uy
let FOLDERID_InternetCache  = makeGuid 0x352481e8u 0x33beus 0x4251us 0xbauy 0x85uy 0x60uy 0x07uy 0xcauy 0xeduy 0xcfuy 0x9duy
let FOLDERID_Temp           = makeGuid 0x3b193882u 0xd3adus 0x4eabus 0x96uy 0x5auy 0x69uy 0x82uy 0x9duy 0x1fuy 0xb5uy 0x9fuy

// ---- Abstract Powerbox Broker Interface -------------------------------------

type PowerboxRequest =
    { IsSave: bool
      Title: string
      DefaultFileName: string
      DefaultExtension: string
      Filters: (string * string) list
      AllowMultiSelect: bool }

type PowerboxOutcome =
    | Granted of string
    | Cancelled
    | Denied

/// Abstract broker seam wired to RBT-OS PowerboxService / NtResources in production
/// or a deterministic mock in host/Wine tests.
type IPowerboxBroker =
    abstract member Choose: PowerboxRequest -> PowerboxOutcome

/// Validate a bare Powerbox alias (RBT-OS kernel flat-name rule from rbtcap.fs / dialogs.c).
let isValidPowerboxAlias (name: string) : bool =
    if String.IsNullOrEmpty name || name.Length >= 64 then false
    else
        let last = name.[name.Length - 1]
        if last = '.' || last = ' ' then false
        else
            let mutable ok = true
            for i in 0 .. name.Length - 1 do
                let c = name.[i]
                if int c < 0x20 || c = '\\' || c = '/' || c = ':' || c = '*' || c = '?'
                   || c = '"' || c = '<' || c = '>' || c = '|' then
                    ok <- false
            ok

/// Validate a granted path returned by the broker: either `P:\<valid-alias>` or a
/// clean absolute Windows path without `..` traversal or control chars.
let isSafeGrantedPath (path: string) : bool =
    if String.IsNullOrEmpty path || path.Length > 1024 then false
    elif path.Length > 3 && (path.[0] = 'P' || path.[0] = 'p') && path.[1] = ':' && path.[2] = '\\' then
        isValidPowerboxAlias (path.Substring(3))
    elif path.Length >= 4 && ((path.[0] >= 'A' && path.[0] <= 'Z') || (path.[0] >= 'a' && path.[0] <= 'z'))
         && path.[1] = ':' && path.[2] = '\\' then
        let mutable ok = true
        let mutable segStart = 3
        for i in 3 .. path.Length do
            if i = path.Length || path.[i] = '\\' then
                let segLen = i - segStart
                if segLen = 0 then ok <- false
                elif segLen = 1 && path.[segStart] = '.' then ok <- false
                elif segLen = 2 && path.[segStart] = '.' && path.[segStart + 1] = '.' then ok <- false
                segStart <- i + 1
            else
                let c = path.[i]
                if int c < 0x20 || c = '/' || c = '*' || c = '?' || c = '"' || c = '<' || c = '>' || c = '|' then
                    ok <- false
        ok
    else false

// Default broker state: Deny-by-default unless a real PowerboxService or test mock is installed.
let mutable private mockMode = 0 // 0 = default deny, 1 = grant mockPath, 2 = cancelled, 3 = denied
let mutable private mockPath = ""
let mutable private lastBrokerRequest : PowerboxRequest option = None

type DefaultPowerboxBroker() =
    interface IPowerboxBroker with
        member _.Choose(req: PowerboxRequest) =
            lastBrokerRequest <- Some req
            if mockMode = 1 && isSafeGrantedPath mockPath then
                Granted mockPath
            elif mockMode = 2 then
                Cancelled
            else
                Denied

let private defaultBroker : IPowerboxBroker = DefaultPowerboxBroker() :> IPowerboxBroker
let mutable private activeBroker : IPowerboxBroker = defaultBroker

let setPowerboxBroker (broker: IPowerboxBroker) : unit =
    activeBroker <- broker

let resetPowerboxBroker () : unit =
    mockMode <- 0
    mockPath <- ""
    lastBrokerRequest <- None
    activeBroker <- defaultBroker

let getLastPowerboxRequest () : PowerboxRequest option =
    lastBrokerRequest

let private invokePowerbox (req: PowerboxRequest) : PowerboxOutcome =
    lastBrokerRequest <- Some req
    match activeBroker.Choose(req) with
    | Granted path when isSafeGrantedPath path ->
        // Grant the exact user-approved path to WIC as well (capability delegation!).
        grantWicFilePath path
        Granted path
    | Granted _ -> Denied
    | Cancelled -> Cancelled
    | Denied -> Denied

// ---- Classic comdlg32.dll (GetOpenFileNameW / GetSaveFileNameW) -------------

let mutable private lastCommDlgError = 0

let getCommDlgExtendedError () : int = lastCommDlgError

let private leafNameOf (path: string) : string =
    let mutable lastSep = -1
    for i in 0 .. path.Length - 1 do
        if path.[i] = '\\' || path.[i] = '/' || path.[i] = ':' then lastSep <- i
    if lastSep >= 0 && lastSep + 1 < path.Length then path.Substring(lastSep + 1) else path

let private extensionOffsetOf (path: string) : int =
    let mutable lastSep = -1
    let mutable lastDot = -1
    for i in 0 .. path.Length - 1 do
        let c = path.[i]
        if c = '\\' || c = '/' || c = ':' then lastSep <- i
        elif c = '.' then lastDot <- i
    if lastDot > lastSep && lastDot + 1 < path.Length then lastDot + 1 else 0

let private readFilterPairs (ptr: int64) : (string * string) list =
    if ptr = 0L then []
    else
        let acc = ResizeArray<string * string>()
        let mutable off = 0
        let mutable running = true
        while running && acc.Count < 32 && off < 8192 do
            let desc = readWideString (ptr + int64 off * 2L) 256
            if desc.Length = 0 then running <- false
            else
                off <- off + desc.Length + 1
                let pat = readWideString (ptr + int64 off * 2L) 256
                if pat.Length = 0 then running <- false
                else
                    off <- off + pat.Length + 1
                    acc.Add(desc, pat)
        List.ofSeq acc

/// Pure-F# Powerbox implementation of GetOpenFileNameW / GetSaveFileNameW.
/// Rejects OFN_ENABLEHOOK, OFN_ENABLETEMPLATE, and OFN_ENABLETEMPLATEHANDLE by construction!
let runOpenSaveFileNameW (ofnPtr: int64) (isSave: bool) : int =
    lastCommDlgError <- 0
    if ofnPtr = 0L then
        lastCommDlgError <- CDERR_INITIALIZATION
        0
    else
        let structSize = read32 ofnPtr
        // Accept Win64 sizeof(OPENFILENAMEW) = 152 or NT4 OPENFILENAME_SIZE_VERSION_400W = 136.
        if structSize <> 152 && structSize <> 136 then
            lastCommDlgError <- CDERR_STRUCTSIZE
            0
        else
            let flags = uint32 (read32 (ofnPtr + 96L))
            let lpfnHook = read64 (ofnPtr + 120L)
            let lpTemplateName = read64 (ofnPtr + 128L)
            // CAPABILITY CURE: refuse hooks and custom templates unconditionally by construction!
            if (flags &&& OFN_ENABLEHOOK) <> 0u || lpfnHook <> 0L then
                lastCommDlgError <- CDERR_NOHOOK
                0
            elif (flags &&& (OFN_ENABLETEMPLATE ||| OFN_ENABLETEMPLATEHANDLE)) <> 0u || lpTemplateName <> 0L then
                lastCommDlgError <- CDERR_NOTEMPLATE
                0
            else
                let lpstrFile = read64 (ofnPtr + 48L)
                let nMaxFile = read32 (ofnPtr + 56L)
                if lpstrFile = 0L || nMaxFile <= 0 then
                    lastCommDlgError <- FNERR_BUFFERTOOSMALL
                    0
                else
                    let lpstrFilter = read64 (ofnPtr + 24L)
                    let lpstrTitle = read64 (ofnPtr + 88L)
                    let lpstrDefExt = read64 (ofnPtr + 104L)
                    let lpstrFileTitle = read64 (ofnPtr + 64L)
                    let nMaxFileTitle = read32 (ofnPtr + 72L)
                    let req =
                        { IsSave = isSave
                          Title = readWideString lpstrTitle 256
                          DefaultFileName = leafNameOf (readWideString lpstrFile (min nMaxFile 256))
                          DefaultExtension = readWideString lpstrDefExt 64
                          Filters = readFilterPairs lpstrFilter
                          AllowMultiSelect = (flags &&& OFN_ALLOWMULTISELECT) <> 0u }
                    match invokePowerbox req with
                    | Cancelled ->
                        lastCommDlgError <- 0
                        0
                    | Denied ->
                        lastCommDlgError <- CDERR_DIALOGFAILURE
                        0
                    | Granted grantedPath ->
                        let needed = grantedPath.Length + 1 + (if req.AllowMultiSelect then 1 else 0)
                        if needed > nMaxFile then
                            write16 lpstrFile (needed &&& 0xFFFF)
                            lastCommDlgError <- FNERR_BUFFERTOOSMALL
                            0
                        else
                            let _ = writeWideString lpstrFile nMaxFile grantedPath
                            if req.AllowMultiSelect && grantedPath.Length + 1 < nMaxFile then
                                write16 (lpstrFile + int64 (grantedPath.Length + 1) * 2L) 0
                            let leaf = leafNameOf grantedPath
                            let fileOffset = grantedPath.Length - leaf.Length
                            let extOffset = extensionOffsetOf grantedPath
                            write16 (ofnPtr + 100L) fileOffset
                            write16 (ofnPtr + 102L) extOffset
                            if lpstrFileTitle <> 0L && nMaxFileTitle > 0 then
                                let _ = writeWideString lpstrFileTitle nMaxFileTitle leaf
                                ()
                            1

// ---- Modern Vista/Win10 COM: IFileOpenDialog / IFileSaveDialog / IShellItem -

let [<Literal>] KindFileOpenDialog = 201
let [<Literal>] KindFileSaveDialog = 202
let [<Literal>] KindShellItem      = 203
let [<Literal>] KindClassFactory   = 204

type FileDialogState =
    { IsSave: bool
      mutable Options: uint32
      mutable FileTypeIndex: uint32
      mutable Filters: (string * string) list
      mutable FileName: string
      mutable DefaultExtension: string
      mutable Title: string
      mutable OkLabel: string
      mutable FileNameLabel: string
      mutable GrantedPath: string option }

type ShellItemState =
    { Path: string }

type ClassFactoryKind =
    | CfWicFactory
    | CfFileOpenDialog
    | CfFileSaveDialog

type ShellComPayload =
    | ShellFileDialog of FileDialogState
    | ShellItem of ShellItemState
    | ShellClassFactory of ClassFactoryKind

type ShellComEntry =
    { mutable Alive: bool
      mutable RefCount: int
      mutable ComPtr: int64
      mutable Payload: ShellComPayload }

let private shellObjects = ResizeArray<ShellComEntry>()
let private shellFreeSlots = ResizeArray<int>()

let mutable private vtblFileOpenDialog = 0L
let mutable private vtblFileSaveDialog = 0L
let mutable private vtblShellItem      = 0L
let mutable private vtblClassFactory   = 0L

let private getShellEntry (self: int64) : ShellComEntry option =
    let slot = comHeaderSlot self
    if slot > 0 && slot <= shellObjects.Count then
        let e = shellObjects.[slot - 1]
        if e.Alive && e.ComPtr = self then Some e else None
    else None

let private allocShellObj (vtable: int64) (kind: int) (payload: ShellComPayload) : int64 =
    let slot =
        if shellFreeSlots.Count > 0 then
            let last = shellFreeSlots.Count - 1
            let s = shellFreeSlots.[last]
            shellFreeSlots.RemoveAt(last)
            s
        else
            shellObjects.Add({ Alive = false; RefCount = 0; ComPtr = 0L; Payload = ShellItem { Path = "" } })
            shellObjects.Count
    let ptr = allocComHeader vtable slot kind
    if ptr = 0L then
        shellFreeSlots.Add(slot)
        0L
    else
        let e = shellObjects.[slot - 1]
        e.Alive <- true
        e.RefCount <- 1
        e.ComPtr <- ptr
        e.Payload <- payload
        ptr

[<NativeCallable>]
let private shellAddRef (self: int64) : int =
    match getShellEntry self with
    | Some e ->
        e.RefCount <- e.RefCount + 1
        e.RefCount
    | None -> 0

[<NativeCallable>]
let private shellRelease (self: int64) : int =
    let slot = comHeaderSlot self
    match getShellEntry self with
    | Some e ->
        e.RefCount <- e.RefCount - 1
        let rc = e.RefCount
        if rc <= 0 then
            let ptr = e.ComPtr
            e.Alive <- false
            e.RefCount <- 0
            e.ComPtr <- 0L
            e.Payload <- ShellItem { Path = "" }
            freeComHeader ptr
            shellFreeSlots.Add(slot)
            0
        else rc
    | None -> 0

[<NativeCallable>]
let private shellQueryInterface (self: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        if riid = 0L then E_INVALIDARG
        else
            match getShellEntry self with
            | None -> E_NOINTERFACE
            | Some e ->
                let ok =
                    if guidEquals riid IID_IUnknown then true
                    else
                        match e.Payload with
                        | ShellFileDialog d ->
                            guidEquals riid IID_IModalWindow
                            || guidEquals riid IID_IFileDialog
                            || (if d.IsSave then guidEquals riid IID_IFileSaveDialog else guidEquals riid IID_IFileOpenDialog)
                        | ShellItem _ ->
                            guidEquals riid IID_IShellItem
                        | ShellClassFactory _ ->
                            guidEquals riid IID_IClassFactory
                if ok then
                    e.RefCount <- e.RefCount + 1
                    write64 ppv self
                    S_OK
                else E_NOINTERFACE

[<NativeCallable>]
let private shNotImpl1 (_self: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private shNotImpl2 (_self: int64) (_a: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private shNotImpl3 (_self: int64) (_a: int64) (_b: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private shNotImpl4 (_self: int64) (_a: int64) (_b: int64) (_c: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private shNotImpl5 (_self: int64) (_a: int64) (_b: int64) (_c: int64) (_d: int64) : int = E_NOTIMPL
[<NativeCallable>]
let private shDenied2 (_self: int64) (_a: int64) : int = E_ACCESSDENIED
[<NativeCallable>]
let private shDenied3 (_self: int64) (_a: int64) (_b: int64) : int = E_ACCESSDENIED

// ---- IShellItem methods (8 slots) -------------------------------------------

[<NativeCallable>]
let private siGetDisplayName (self: int64) (sigdnName: int) (ppszName: int64) : int =
    if ppszName = 0L then E_POINTER
    else
        write64 ppszName 0L
        match getShellEntry self with
        | Some e ->
            match e.Payload with
            | ShellItem item ->
                let text =
                    if sigdnName = SIGDN_NORMALDISPLAY then leafNameOf item.Path
                    elif sigdnName = SIGDN_FILESYSPATH || sigdnName = SIGDN_DESKTOPABSOLUTEPARSING then item.Path
                    else item.Path
                let ptr = allocCoTaskWideString text
                if ptr = 0L then E_OUTOFMEMORY
                else write64 ppszName ptr; S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private siGetAttributes (_self: int64) (mask: uint32) (pAttribs: int64) : int =
    if pAttribs = 0L then E_POINTER
    else
        let fileSysAttr = 0x40000000u // SFGAO_FILESYSTEM
        write32 pAttribs (int (mask &&& fileSysAttr))
        S_OK

let private compareIgnoreCase (a: string) (b: string) : int =
    let minLen = if a.Length < b.Length then a.Length else b.Length
    let mutable diff = 0
    let mutable i = 0
    while diff = 0 && i < minLen do
        let ca = let c = int a.[i] in if c >= 65 && c <= 90 then c + 32 else c
        let cb = let c = int b.[i] in if c >= 65 && c <= 90 then c + 32 else c
        if ca < cb then diff <- -1
        elif ca > cb then diff <- 1
        i <- i + 1
    if diff <> 0 then diff
    elif a.Length < b.Length then -1
    elif a.Length > b.Length then 1
    else 0

[<NativeCallable>]
let private siCompare (self: int64) (other: int64) (_hint: uint32) (piOrder: int64) : int =
    if piOrder = 0L then E_POINTER
    elif other = 0L then E_INVALIDARG
    else
        match getShellEntry self, getShellEntry other with
        | Some e1, Some e2 ->
            match e1.Payload, e2.Payload with
            | ShellItem s1, ShellItem s2 ->
                let ord = compareIgnoreCase s1.Path s2.Path
                write32 piOrder ord
                if ord = 0 then S_OK else S_FALSE
            | _ -> E_INVALIDARG
        | _ -> E_INVALIDARG

// ---- IFileDialog / IFileOpenDialog / IFileSaveDialog methods ----------------

[<NativeCallable>]
let private fdShow (self: int64) (_hwndOwner: int64) : int =
    match getShellEntry self with
    | Some e ->
        match e.Payload with
        | ShellFileDialog d ->
            d.GrantedPath <- None
            let req =
                { IsSave = d.IsSave
                  Title = d.Title
                  DefaultFileName = d.FileName
                  DefaultExtension = d.DefaultExtension
                  Filters = d.Filters
                  AllowMultiSelect = (d.Options &&& 0x200u) <> 0u } // FOS_ALLOWMULTISELECT
            match invokePowerbox req with
            | Granted path ->
                d.GrantedPath <- Some path
                S_OK
            | Cancelled -> HRESULT_CANCELLED
            | Denied -> E_ACCESSDENIED
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetFileTypes (self: int64) (cFileTypes: uint32) (rgFilterSpec: int64) : int =
    if cFileTypes > 0u && rgFilterSpec = 0L then E_INVALIDARG
    else
        match getShellEntry self with
        | Some e ->
            match e.Payload with
            | ShellFileDialog d ->
                let count = if int cFileTypes > 64 then 64 else int cFileTypes
                let list = ResizeArray<string * string>()
                for i in 0 .. count - 1 do
                    let entry = rgFilterSpec + int64 i * 16L
                    let name = readWideString (read64 entry) 256
                    let spec = readWideString (read64 (entry + 8L)) 256
                    list.Add(name, spec)
                d.Filters <- List.ofSeq list
                S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetFileTypeIndex (self: int64) (idx: uint32) : int =
    match getShellEntry self with
    | Some e ->
        match e.Payload with
        | ShellFileDialog d -> d.FileTypeIndex <- idx; S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private fdGetFileTypeIndex (self: int64) (pIdx: int64) : int =
    if pIdx = 0L then E_POINTER
    else
        match getShellEntry self with
        | Some e ->
            match e.Payload with
            | ShellFileDialog d -> write32 pIdx (int d.FileTypeIndex); S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetOptions (self: int64) (fos: uint32) : int =
    match getShellEntry self with
    | Some e ->
        match e.Payload with
        | ShellFileDialog d -> d.Options <- fos; S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private fdGetOptions (self: int64) (pFos: int64) : int =
    if pFos = 0L then E_POINTER
    else
        match getShellEntry self with
        | Some e ->
            match e.Payload with
            | ShellFileDialog d -> write32 pFos (int d.Options); S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetFileName (self: int64) (pszName: int64) : int =
    if pszName = 0L then E_INVALIDARG
    else
        match getShellEntry self with
        | Some e ->
            match e.Payload with
            | ShellFileDialog d -> d.FileName <- readWideString pszName 256; S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private fdGetFileName (self: int64) (ppszName: int64) : int =
    if ppszName = 0L then E_POINTER
    else
        write64 ppszName 0L
        match getShellEntry self with
        | Some e ->
            match e.Payload with
            | ShellFileDialog d ->
                let name = match d.GrantedPath with Some p -> leafNameOf p | None -> d.FileName
                let ptr = allocCoTaskWideString name
                if ptr = 0L then E_OUTOFMEMORY
                else write64 ppszName ptr; S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetTitle (self: int64) (pszTitle: int64) : int =
    match getShellEntry self with
    | Some e ->
        match e.Payload with
        | ShellFileDialog d -> d.Title <- readWideString pszTitle 256; S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetOkButtonLabel (self: int64) (pszText: int64) : int =
    match getShellEntry self with
    | Some e ->
        match e.Payload with
        | ShellFileDialog d -> d.OkLabel <- readWideString pszText 128; S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetFileNameLabel (self: int64) (pszLabel: int64) : int =
    match getShellEntry self with
    | Some e ->
        match e.Payload with
        | ShellFileDialog d -> d.FileNameLabel <- readWideString pszLabel 128; S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private fdGetResult (self: int64) (ppsi: int64) : int =
    if ppsi = 0L then E_POINTER
    else
        write64 ppsi 0L
        match getShellEntry self with
        | Some e ->
            match e.Payload with
            | ShellFileDialog d ->
                // Return ONLY the user-selected granted path — never an arbitrary or pre-Show path!
                match d.GrantedPath with
                | None -> E_UNEXPECTED
                | Some granted ->
                    let itemPtr = allocShellObj vtblShellItem KindShellItem (ShellItem { Path = granted })
                    if itemPtr = 0L then E_OUTOFMEMORY
                    else write64 ppsi itemPtr; S_OK
            | _ -> E_INVALIDARG
        | None -> E_INVALIDARG

[<NativeCallable>]
let private fdSetDefaultExtension (self: int64) (pszExt: int64) : int =
    match getShellEntry self with
    | Some e ->
        match e.Payload with
        | ShellFileDialog d -> d.DefaultExtension <- readWideString pszExt 64; S_OK
        | _ -> E_INVALIDARG
    | None -> E_INVALIDARG

[<NativeCallable>]
let private fdClose (_self: int64) (_hr: int) : int = S_OK

// ---- IClassFactory (5 slots) + Unified DllGetClassObject --------------------

let private createFileDialogCom (isSave: bool) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        let okIid =
            riid = 0L
            || guidEquals riid IID_IUnknown
            || guidEquals riid IID_IModalWindow
            || guidEquals riid IID_IFileDialog
            || (if isSave then guidEquals riid IID_IFileSaveDialog else guidEquals riid IID_IFileOpenDialog)
        if not okIid then E_NOINTERFACE
        else
            let state =
                { IsSave = isSave
                  Options = 0u
                  FileTypeIndex = 1u
                  Filters = []
                  FileName = ""
                  DefaultExtension = ""
                  Title = ""
                  OkLabel = ""
                  FileNameLabel = ""
                  GrantedPath = None }
            let vtbl = if isSave then vtblFileSaveDialog else vtblFileOpenDialog
            let kind = if isSave then KindFileSaveDialog else KindFileOpenDialog
            let ptr = allocShellObj vtbl kind (ShellFileDialog state)
            if ptr = 0L then E_OUTOFMEMORY
            else write64 ppv ptr; S_OK

[<NativeCallable>]
let private cfCreateInstance (self: int64) (pUnkOuter: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        if pUnkOuter <> 0L then CLASS_E_NOAGGREGATION
        else
            match getShellEntry self with
            | Some e ->
                match e.Payload with
                | ShellClassFactory CfWicFactory -> createWicImagingFactory riid ppv
                | ShellClassFactory CfFileOpenDialog -> createFileDialogCom false riid ppv
                | ShellClassFactory CfFileSaveDialog -> createFileDialogCom true riid ppv
                | _ -> E_UNEXPECTED
            | None -> E_UNEXPECTED

[<NativeCallable>]
let private cfLockServer (_self: int64) (_fLock: int) : int = S_OK

let private setSlot (vtbl: int64) (idx: int) (fnPtr: int64) : unit =
    write64 (vtbl + int64 idx * 8L) fnPtr

let ensureShellVtables () : unit =
    if vtblClassFactory = 0L then
        let page = allocNativePages 4096L
        if page <> 0L then
            let qi = nativeFnPtr shellQueryInterface
            let ar = nativeFnPtr shellAddRef
            let rl = nativeFnPtr shellRelease
            let s1 = nativeFnPtr shNotImpl1
            let s2 = nativeFnPtr shNotImpl2
            let s3 = nativeFnPtr shNotImpl3
            let s4 = nativeFnPtr shNotImpl4
            let s5 = nativeFnPtr shNotImpl5
            let d2 = nativeFnPtr shDenied2
            let d3 = nativeFnPtr shDenied3

            // 1. IClassFactory (5 slots) at +0
            let vcf = page
            setSlot vcf 0 qi; setSlot vcf 1 ar; setSlot vcf 2 rl
            setSlot vcf 3 (nativeFnPtr cfCreateInstance)
            setSlot vcf 4 (nativeFnPtr cfLockServer)
            vtblClassFactory <- vcf

            // 2. IShellItem (8 slots) at +64
            let vsi = page + 64L
            setSlot vsi 0 qi; setSlot vsi 1 ar; setSlot vsi 2 rl
            setSlot vsi 3 s5 // BindToHandler
            setSlot vsi 4 s2 // GetParent
            setSlot vsi 5 (nativeFnPtr siGetDisplayName)
            setSlot vsi 6 (nativeFnPtr siGetAttributes)
            setSlot vsi 7 (nativeFnPtr siCompare)
            vtblShellItem <- vsi

            let fillFileDialogCommon (v: int64) =
                setSlot v 0 qi; setSlot v 1 ar; setSlot v 2 rl
                setSlot v 3 (nativeFnPtr fdShow)
                setSlot v 4 (nativeFnPtr fdSetFileTypes)
                setSlot v 5 (nativeFnPtr fdSetFileTypeIndex)
                setSlot v 6 (nativeFnPtr fdGetFileTypeIndex)
                setSlot v 7 d3 // Advise: refused (no hook injection)
                setSlot v 8 d2 // Unadvise
                setSlot v 9 (nativeFnPtr fdSetOptions)
                setSlot v 10 (nativeFnPtr fdGetOptions)
                setSlot v 11 s2 // SetDefaultFolder
                setSlot v 12 s2 // SetFolder
                setSlot v 13 s2 // GetFolder
                setSlot v 14 s2 // GetCurrentSelection
                setSlot v 15 (nativeFnPtr fdSetFileName)
                setSlot v 16 (nativeFnPtr fdGetFileName)
                setSlot v 17 (nativeFnPtr fdSetTitle)
                setSlot v 18 (nativeFnPtr fdSetOkButtonLabel)
                setSlot v 19 (nativeFnPtr fdSetFileNameLabel)
                setSlot v 20 (nativeFnPtr fdGetResult)
                setSlot v 21 s3 // AddPlace
                setSlot v 22 (nativeFnPtr fdSetDefaultExtension)
                setSlot v 23 (nativeFnPtr fdClose)
                setSlot v 24 s2 // SetClientGuid
                setSlot v 25 s1 // ClearClientData
                setSlot v 26 d2 // SetFilter: refused

            // 3. IFileOpenDialog (29 slots = 232 bytes) at +160
            let vfo = page + 160L
            fillFileDialogCommon vfo
            setSlot vfo 27 s2 // GetResults
            setSlot vfo 28 s2 // GetSelectedItems
            vtblFileOpenDialog <- vfo

            // 4. IFileSaveDialog (32 slots = 256 bytes) at +416
            let vfs = page + 416L
            fillFileDialogCommon vfs
            setSlot vfs 27 s2 // SetSaveAsItem
            setSlot vfs 28 s2 // SetProperties
            setSlot vfs 29 s3 // SetCollectedProperties
            setSlot vfs 30 s2 // GetProperties
            setSlot vfs 31 s5 // ApplyProperties
            vtblFileSaveDialog <- vfs

// ---- SHGetKnownFolderPath (isolated per-profile paths) ----------------------

let mutable private profileRoot = "C:\\Users\\RbtProfile"

let setProfileRoot (root: string) : unit =
    if not (String.IsNullOrEmpty root) then
        profileRoot <- if root.EndsWith("\\") then root.Substring(0, root.Length - 1) else root

let getProfileRoot () : string = profileRoot

let resolveKnownFolder (rfidPtr: int64) : string option =
    if guidEquals rfidPtr FOLDERID_Documents then Some (profileRoot + "\\Documents")
    elif guidEquals rfidPtr FOLDERID_Downloads then Some (profileRoot + "\\Downloads")
    elif guidEquals rfidPtr FOLDERID_LocalAppData then Some (profileRoot + "\\AppData\\Local")
    elif guidEquals rfidPtr FOLDERID_RoamingAppData then Some (profileRoot + "\\AppData\\Roaming")
    elif guidEquals rfidPtr FOLDERID_Desktop then Some (profileRoot + "\\Desktop")
    elif guidEquals rfidPtr FOLDERID_Temp || guidEquals rfidPtr FOLDERID_InternetCache then
        Some (profileRoot + "\\AppData\\Local\\Temp")
    else None

// ---- CommandLineToArgvW (exact Microsoft Win32 quoting & backslash rules) ---

/// Pure-F# exact implementation of Microsoft Windows CommandLineToArgvW parsing rules.
let parseCommandLineArgs (cmdLine: string) : string[] =
    let args = ResizeArray<string>()
    let n = cmdLine.Length
    let mutable i = 0
    let isSpace c = c = ' ' || c = '\t'
    while i < n && isSpace cmdLine.[i] do i <- i + 1
    if i >= n then
        // Empty command line: return 1 empty argv[0]
        [| "" |]
    else
        // Argument 0: special Win32 rule — backslashes do NOT escape quotes!
        let buf0 = ResizeArray<char>()
        let mutable inQuote0 = false
        while i < n && (inQuote0 || not (isSpace cmdLine.[i])) do
            let c = cmdLine.[i]
            if c = '"' then inQuote0 <- not inQuote0
            else buf0.Add(c)
            i <- i + 1
        args.Add(String(buf0.ToArray()))

        // Subsequent arguments: 2N backslashes + '"' => N backslashes + toggle quote;
        // 2N+1 backslashes + '"' => N backslashes + literal '"'; '""' inside quote => literal '"'.
        while i < n do
            while i < n && isSpace cmdLine.[i] do i <- i + 1
            if i < n then
                let buf = ResizeArray<char>()
                let mutable inQuote = false
                let mutable doneArg = false
                while i < n && not doneArg do
                    let c = cmdLine.[i]
                    if not inQuote && isSpace c then
                        doneArg <- true
                    elif c = '\\' then
                        let mutable bs = 0
                        while i < n && cmdLine.[i] = '\\' do
                            bs <- bs + 1
                            i <- i + 1
                        if i < n && cmdLine.[i] = '"' then
                            for _ in 1 .. (bs / 2) do buf.Add('\\')
                            if (bs &&& 1) = 1 then
                                buf.Add('"')
                                i <- i + 1
                            else
                                if inQuote && i + 1 < n && cmdLine.[i + 1] = '"' then
                                    buf.Add('"')
                                    i <- i + 2
                                else
                                    inQuote <- not inQuote
                                    i <- i + 1
                        else
                            for _ in 1 .. bs do buf.Add('\\')
                    elif c = '"' then
                        if inQuote && i + 1 < n && cmdLine.[i + 1] = '"' then
                            buf.Add('"')
                            i <- i + 2
                        else
                            inQuote <- not inQuote
                            i <- i + 1
                    else
                        buf.Add(c)
                        i <- i + 1
                args.Add(String(buf.ToArray()))
        args.ToArray()

// ---- ShellExecuteW / ShellExecuteExW (ShellActivation exact-grant protocol) -

let private isDigit (c: char) = c >= '0' && c <= '9'
let private isLower (c: char) = c >= 'a' && c <= 'z'
let private isAlnum (c: char) = isDigit c || isLower c || (c >= 'A' && c <= 'Z')

let private hasPrefix (s: string) (prefix: string) =
    let mutable same = s.Length > prefix.Length
    let mutable i = 0
    while same && i < prefix.Length do
        same <- s.[i] = prefix.[i]
        i <- i + 1
    same

let private isAppId (s: string) (first: int) =
    let mutable ok = s.Length - first <= 128
    let mutable separated = true
    for i in first .. s.Length - 1 do
        let c = s.[i]
        if isAlnum c then separated <- false
        elif (c = '.' || c = '-' || c = '_') && not separated then separated <- true
        else ok <- false
    ok && not separated

let private isDosDevice (s: string) (first: int) (last: int) =
    let mutable stop = first
    while stop < last && s.[stop] <> '.' do stop <- stop + 1
    while stop > first && s.[stop - 1] = ' ' do stop <- stop - 1
    let isNamed (u: string) (l: string) =
        let mutable same = true
        for i in 0 .. 2 do
            let c = s.[first + i]
            if c <> u.[i] && c <> l.[i] then same <- false
        same
    if stop - first = 3 then
        isNamed "CON" "con" || isNamed "PRN" "prn" || isNamed "AUX" "aux" || isNamed "NUL" "nul"
    elif stop - first = 4 then
        isDigit s.[first + 3] && (isNamed "COM" "com" || isNamed "LPT" "lpt")
    else false

let private isCanonicalDocFileName (s: string) (first: int) =
    let stem = s.Length - 4
    if stem <= first || s.Length - first > 128
       || s.[stem] <> '.' || s.[stem + 1] <> 't' || s.[stem + 2] <> 'x' || s.[stem + 3] <> 't' then false
    else
        let mutable ok = true
        let mutable prev = '.'
        for i in first .. stem - 1 do
            let c = s.[i]
            if c = '.' then (if prev = '.' || prev = ' ' then ok <- false)
            elif c = ' ' then (if prev = '.' then ok <- false)
            elif not (isAlnum c || c = '-' || c = '_' || c = '(' || c = ')') then ok <- false
            prev <- c
        ok && prev <> '.' && prev <> ' ' && not (isDosDevice s first stem)

let private isDnsLabel (s: string) (first: int) (last: int) =
    let mutable ok = last > first && last - first <= 63 && s.[first] <> '-' && s.[last - 1] <> '-'
    for i in first .. last - 1 do
        if not (isLower s.[i] || isDigit s.[i] || s.[i] = '-') then ok <- false
    ok

let private findHostEnd (s: string) (first: int) =
    let mutable ok = true
    let mutable labels = 0
    let mutable start = first
    let mutable i = first
    while i < s.Length && s.[i] <> '/' do
        if s.[i] = '.' then
            if not (isDnsLabel s start i) then ok <- false
            labels <- labels + 1
            start <- i + 1
        i <- i + 1
    if ok && labels > 0 && i < s.Length && isDnsLabel s start i && isLower s.[start] && i - first <= 253 then i
    else -1

let private isUriPathChar (c: char) =
    isAlnum c || c = '-' || c = '.' || c = '_' || c = '~' || c = '!' || c = '$' || c = '&' || c = '\''
    || c = '(' || c = ')' || c = '*' || c = '+' || c = ',' || c = ';' || c = '=' || c = ':' || c = '@'

let private isSafeUriPath (s: string) (first: int) =
    let mutable ok = true
    let mutable start = first + 1
    for i in first + 1 .. s.Length do
        if i = s.Length || s.[i] = '/' then
            let sz = i - start
            if sz = 0 then (if i < s.Length then ok <- false)
            elif sz = 1 && s.[start] = '.' then ok <- false
            elif sz = 2 && s.[start] = '.' && s.[start + 1] = '.' then ok <- false
            start <- i + 1
        elif not (isUriPathChar s.[i]) then ok <- false
    ok

/// Exact canonical target language from RbtShell.fs / ShellActivation.fs.
let isCanonicalShellTarget (target: string) : bool =
    if String.IsNullOrEmpty target || target.Length > 1024 then false
    elif hasPrefix target "rbt-app:" then isAppId target 8
    elif hasPrefix target "C:\\Documents\\" then isCanonicalDocFileName target 13
    elif hasPrefix target "https://" then
        let pathIdx = findHostEnd target 8
        pathIdx >= 0 && isSafeUriPath target pathIdx
    else false

let private isOpenVerb (verb: string) : bool =
    verb.Length = 4
    && (verb.[0] = 'o' || verb.[0] = 'O')
    && (verb.[1] = 'p' || verb.[1] = 'P')
    && (verb.[2] = 'e' || verb.[2] = 'E')
    && (verb.[3] = 'n' || verb.[3] = 'N')

type ShellGrant =
    { Target: string
      mutable Active: bool
      Run: unit -> bool }

let private shellGrants = ResizeArray<ShellGrant>()
let mutable private shellActivationCount = 0

let bindShellGrant (target: string) (run: unit -> bool) : bool =
    if not (isCanonicalShellTarget target) || shellGrants.Count >= 64 then false
    else
        let mutable exists = false
        for i in 0 .. shellGrants.Count - 1 do
            if shellGrants.[i].Active && shellGrants.[i].Target = target then exists <- true
        if exists then false
        else
            shellGrants.Add({ Target = target; Active = true; Run = run })
            true

let clearShellGrants () : unit =
    shellGrants.Clear()
    shellActivationCount <- 0

let getShellActivationCount () : int = shellActivationCount

let tryActivateShellTarget (verb: string) (target: string) (parameters: string) (directory: string) (mask: int64) : bool =
    if not (String.IsNullOrEmpty parameters) || not (String.IsNullOrEmpty directory)
       || (mask <> 0L && mask <> SEE_MASK_FLAG_NO_UI)
       || not (isOpenVerb verb)
       || not (isCanonicalShellTarget target) then
        false
    else
        let mutable matched : ShellGrant option = None
        for i in 0 .. shellGrants.Count - 1 do
            let g = shellGrants.[i]
            if g.Active && g.Target = target then matched <- Some g
        match matched with
        | None -> false
        | Some g ->
            if g.Run () then
                shellActivationCount <- shellActivationCount + 1
                true
            else false

// ---- Public Win64 Exports (comdlg32, shell32, unified DllGetClassObject) ----

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetOpenFileNameW")>]
let exportGetOpenFileNameW (lpofn: int64) : int =
    runOpenSaveFileNameW lpofn false

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_GetSaveFileNameW")>]
let exportGetSaveFileNameW (lpofn: int64) : int =
    runOpenSaveFileNameW lpofn true

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CommDlgExtendedError")>]
let exportCommDlgExtendedError () : int =
    getCommDlgExtendedError ()

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_SHGetKnownFolderPath")>]
let exportSHGetKnownFolderPath (rfid: int64) (_dwFlags: uint32) (hToken: int64) (ppszPath: int64) : int =
    if ppszPath = 0L then E_INVALIDARG
    else
        write64 ppszPath 0L
        if rfid = 0L then E_INVALIDARG
        elif hToken <> 0L then E_ACCESSDENIED
        else
            match resolveKnownFolder rfid with
            | None -> E_FILENOTFOUND
            | Some folder ->
                let ptr = allocCoTaskWideString folder
                if ptr = 0L then E_OUTOFMEMORY
                else write64 ppszPath ptr; S_OK

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_CommandLineToArgvW")>]
let exportCommandLineToArgvW (lpCmdLine: int64) (pNumArgs: int64) : int64 =
    if pNumArgs = 0L then
        winSetLastError ERROR_INVALID_PARAMETER
        0L
    else
        let text = if lpCmdLine = 0L then "" else readWideString lpCmdLine 32768
        let parsed = parseCommandLineArgs text
        let count = parsed.Length
        let ptrTableBytes = int64 (count + 1) * 8L
        let mutable charTotal = 0L
        for i in 0 .. count - 1 do
            charTotal <- charTotal + int64 (parsed.[i].Length + 1)
        let totalBytes = ptrTableBytes + charTotal * 2L
        let block = localAllocZero totalBytes
        if block = 0L then
            write32 pNumArgs 0
            0L
        else
            let mutable strAddr = block + ptrTableBytes
            for i in 0 .. count - 1 do
                write64 (block + int64 i * 8L) strAddr
                let s = parsed.[i]
                for j in 0 .. s.Length - 1 do
                    write16 (strAddr + int64 j * 2L) (int s.[j])
                write16 (strAddr + int64 s.Length * 2L) 0
                strAddr <- strAddr + int64 (s.Length + 1) * 2L
            write64 (block + int64 count * 8L) 0L
            write32 pNumArgs count
            block

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShellExecuteW")>]
let exportShellExecuteW (_hwnd: int64) (lpVerb: int64) (lpFile: int64) (lpParams: int64) (lpDir: int64) (_nShow: int) : int64 =
    let verb = readWideString lpVerb 64
    let file = readWideString lpFile 1025
    let parms = readWideString lpParams 1025
    let dir = readWideString lpDir 1025
    if tryActivateShellTarget verb file parms dir 0L then SE_OK_HINSTANCE
    else
        winSetLastError ERROR_ACCESS_DENIED
        SE_ERR_ACCESSDENIED

[<UnmanagedCallersOnly(EntryPoint = "rbt_nt_ShellExecuteExW")>]
let exportShellExecuteExW (pExecInfo: int64) : int =
    if pExecInfo = 0L || read32 pExecInfo <> 112 then
        winSetLastError ERROR_INVALID_PARAMETER
        0
    else
        write64 (pExecInfo + 104L) 0L // hProcess = NULL
        let mask = readU32 (pExecInfo + 4L)
        let verb = readWideString (read64 (pExecInfo + 16L)) 64
        let file = readWideString (read64 (pExecInfo + 24L)) 1025
        let parms = readWideString (read64 (pExecInfo + 32L)) 1025
        let dir = readWideString (read64 (pExecInfo + 40L)) 1025
        if tryActivateShellTarget verb file parms dir mask then
            write64 (pExecInfo + 56L) SE_OK_HINSTANCE
            1
        else
            write64 (pExecInfo + 56L) SE_ERR_ACCESSDENIED
            winSetLastError ERROR_ACCESS_DENIED
            0

/// Unified COM DllGetClassObject handler for WIC + Shell CLSIDs:
/// serves CLSID_WICImagingFactory, CLSID_WICImagingFactory2,
/// CLSID_FileOpenDialog, and CLSID_FileSaveDialog!
/// Dispatched by canonical Rbt.Nt.ComDispatch alongside mmdevapi.dll.
let dispatchWicShellClassObject (rclsid: int64) (riid: int64) (ppv: int64) : int =
    if ppv = 0L then E_POINTER
    else
        write64 ppv 0L
        if rclsid = 0L || riid = 0L then E_INVALIDARG
        elif not (guidEquals riid IID_IClassFactory) && not (guidEquals riid IID_IUnknown) then E_NOINTERFACE
        else
            ensureWicVtables ()
            ensureShellVtables ()
            let kindOpt =
                if guidEquals rclsid CLSID_WICImagingFactory || guidEquals rclsid CLSID_WICImagingFactory2 then
                    Some CfWicFactory
                elif guidEquals rclsid CLSID_FileOpenDialog then
                    Some CfFileOpenDialog
                elif guidEquals rclsid CLSID_FileSaveDialog then
                    Some CfFileSaveDialog
                else None
            match kindOpt with
            | None -> CLASS_E_CLASSNOTAVAILABLE
            | Some cfKind ->
                let ptr = allocShellObj vtblClassFactory KindClassFactory (ShellClassFactory cfKind)
                if ptr = 0L then E_OUTOFMEMORY
                else write64 ppv ptr; S_OK

let liveShellComCount () : int =
    let mutable n = 0
    for i in 0 .. shellObjects.Count - 1 do
        if shellObjects.[i].Alive then n <- n + 1
    n

// ---- Private Test/Broker Configuration Hooks on rbt_nt.dll ------------------

[<UnmanagedCallersOnly(EntryPoint = "RbtPowerboxConfigureMock")>]
let exportPowerboxConfigureMock (mode: int) (pathW: int64) : int =
    mockMode <- mode
    mockPath <- if pathW = 0L then "" else readWideString pathW 1024
    activeBroker <- defaultBroker
    S_OK

[<UnmanagedCallersOnly(EntryPoint = "RbtPowerboxResetMock")>]
let exportPowerboxResetMock () : int =
    resetPowerboxBroker ()
    S_OK

[<UnmanagedCallersOnly(EntryPoint = "RbtShellBindGrant")>]
let exportShellBindGrant (targetW: int64) : int =
    if targetW = 0L then E_INVALIDARG
    else
        let target = readWideString targetW 1025
        if bindShellGrant target (fun () -> true) then S_OK else E_INVALIDARG

[<UnmanagedCallersOnly(EntryPoint = "RbtShellClearGrants")>]
let exportShellClearGrants () : int =
    clearShellGrants ()
    S_OK

[<UnmanagedCallersOnly(EntryPoint = "RbtShellActivationCount")>]
let exportShellActivationCount () : int =
    getShellActivationCount ()

[<UnmanagedCallersOnly(EntryPoint = "RbtShellSetProfileRoot")>]
let exportShellSetProfileRoot (rootW: int64) : int =
    if rootW = 0L then E_INVALIDARG
    else
        setProfileRoot (readWideString rootW 1024)
        S_OK
