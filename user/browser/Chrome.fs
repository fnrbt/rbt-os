module BrowserChrome

open App.Chrome
open App.Shell.Controls
open App.Shell.Pointer
open Rbt.Renderer
open Wisp.Layout
open Wisp.Reactive

// A host drains at most one operation after each input. Back/forward already
// advanced the history cursor; they require a load, not another history push.
type Kind = Navigate | Reload | Select | NewTab | CloseTab | InstallPwa
type Action = { Kind: Kind; TabId: int; Url: string; ClosedId: int }

type private Tab =
    { Id: int
      mutable Title: string
      mutable History: NavigationHistory }

type private Model =
    { Width: int
      Chrome: ChromeState
      Tabs: ResizeArray<Tab>
      mutable Current: Tab
      mutable NextId: int
      mutable Pending: Action option
      mutable Settings: bool
      mutable Dirty: bool }

type State = private {
    Model: Model
    Root: Element
    SettingsRoot: Element
    Callbacks: ChromeCallbacks
    Dispose: unit -> unit
    Pointer: Pointer
    mutable X: int
    mutable Y: int
    mutable Pressed: bool
    mutable Frame: Framebuffer
}

let active state = state.Model.Current.Id
let dirty state = state.Model.Dirty
let height state = int (currentHeight state.Model.Chrome)
let internal geometry state = App.Chrome.geometry state.Model.Chrome

let take state =
    let action = state.Model.Pending
    state.Model.Pending <- None
    action

let private makeTab id url =
    { Id = id; Title = if url = "" then "New Tab" else url
      History = NavigationHistory.push url NavigationHistory.empty }

// Leave room for the close controls, padding and the new-tab button. The
// natural-width Wisp row otherwise lets long titles cover later hit targets.
let private fitTitle width (title: string) =
    let font = Font.regular ()
    let mutable label = if title.Length > 20 then title.Substring(0, 17) + "..." else title
    let mutable n = label.Length
    while n > 1 && Text.measureWidth font 12.0 label > width do
        n <- n - 1
        label <- if n > 4 then title.Substring(0, n - 3) + "..." else title.Substring(0, n)
    label

let private publishTabs model =
    let width = float (model.Width - 40) / float model.Tabs.Count - 50.0
    model.Chrome.Tabs.Value <-
        [ for t in model.Tabs ->
            { Id = t.Id; Title = fitTitle width t.Title; Url = t.History.Current } ]
    refresh model.Chrome
    model.Dirty <- true

let private sync model =
    let chrome = model.Chrome
    let h = model.Current.History
    chrome.ActiveTabId.Value <- model.Current.Id
    chrome.Url.Value <- h.Current
    if not chrome.UrlField.IsFocused then chrome.UrlInput.Value <- h.Current
    chrome.CanGoBack.Value <- NavigationHistory.canGoBack h
    chrome.CanGoForward.Value <- NavigationHistory.canGoForward h
    chrome.IsBookmarked.Value <- chrome.Bookmarks.Peek() |> List.exists (fun (_, url) -> url = h.Current)
    model.Dirty <- true

let private request model kind closedId =
    Focus.blur ()
    model.Settings <- false
    sync model
    model.Pending <- Some { Kind = kind; TabId = model.Current.Id; Url = model.Current.History.Current; ClosedId = closedId }

let private visit model history =
    model.Current.History <- history
    model.Current.Title <- history.Current
    publishTabs model
    request model Navigate -1

let private push model url =
    if url <> "" then visit model (NavigationHistory.push url model.Current.History)

let navigate state url = push state.Model url

// A redirect replaces the pending entry. A late title from an inactive tab
// must neither change the selected tab nor overwrite a user's address edit.
let commit state tabId url title =
    let model = state.Model
    for t in model.Tabs do
        if t.Id = tabId then
            let label = if title <> "" then title elif url <> "" then url else "New Tab"
            if t.History.Current <> url || t.Title <> label then
                if t.History.Current <> url then t.History <- { t.History with Current = url }
                t.Title <- label
                if t.Id = model.Current.Id then sync model
                publishTabs model

let private settings model show =
    Focus.blur ()
    model.Settings <- show
    model.Dirty <- true

let setPwaState state canInstall installed =
    state.Model.Chrome.CanInstallPwa.Value <- canInstall
    state.Model.Chrome.IsPwaInstalled.Value <- installed
    state.Model.Dirty <- true

let private makeCallbacks model =
    let chrome = model.Chrome
    let move f () =
        match f model.Current.History with
        | Some h -> visit model h
        | None -> ()
    let select id =
        for t in model.Tabs do
            if t.Id = id && t.Id <> model.Current.Id then
                model.Current <- t
                request model Select -1
    let newTab () =
        if model.Tabs.Count < 4 then
            let t = makeTab model.NextId ""
            model.NextId <- model.NextId + 1
            model.Tabs.Add t
            model.Current <- t
            publishTabs model
            request model NewTab -1
            focusUrlBar chrome
    let close id =
        if model.Tabs.Count > 1 then
            let mutable i = 0
            while i < model.Tabs.Count && model.Tabs.[i].Id <> id do i <- i + 1
            if i < model.Tabs.Count then
                model.Tabs.RemoveAt i
                if model.Current.Id = id then model.Current <- model.Tabs.[0]
                publishTabs model
                request model CloseTab id
    let bookmark () =
        let url = model.Current.History.Current
        if url <> "" then
            let items = chrome.Bookmarks.Peek()
            chrome.Bookmarks.Value <-
                if chrome.IsBookmarked.Peek() then items |> List.filter (fun (_, u) -> u <> url)
                else (model.Current.Title, url) :: items
            sync model
    { OnNavigate = push model
      OnBack = move NavigationHistory.goBack
      OnForward = move NavigationHistory.goForward
      OnReload = fun () -> request model Reload -1
      OnSelectTab = select; OnCloseTab = close; OnNewTab = newTab
      OnToggleBookmark = bookmark; OnOpenSettings = fun () -> settings model true }

let private searchSettings model =
    let current = model.Chrome.SearchEngine
    let dismiss () = settings model false
    background theme.Panel (padXY 6.0 2.0 (columnA MStart CStretch 2.0 [
        rowA MStart CCenter 6.0 [ expanded 1 (labelDim "Search engine"); button always dismiss (smallButton "Close") ]
        rowA MStart CCenter 4.0 [
            for label, url in searchEnginePresets ->
                button always (fun () -> current.Value <- url; dismiss ())
                    (toggleButton label (fun () -> current.Peek() = url))
        ]
    ]))

let createWithFonts width initialUrl (regular: Text.FontData) (bold: Text.FontData) =
    Font.install regular bold
    let chrome = createChromeState ()
    let first = makeTab 0 initialUrl
    let tabs = ResizeArray<Tab>()
    tabs.Add first
    let model =
        { Width = width; Chrome = chrome; Tabs = tabs; Current = first; NextId = 1
          Pending = None; Settings = false; Dirty = true }
    chrome.OnInstallPwa <- fun () -> request model InstallPwa -1
    publishTabs model
    sync model
    let callbacks = makeCallbacks model
    createRoot (fun dispose ->
        let root = mount chrome (fun () -> callbacks)
        let panel = searchSettings model
        let invalidate () = model.Dirty <- true
        root.OnInvalidate <- Some invalidate
        panel.OnInvalidate <- Some invalidate
        { Model = model; Root = root; SettingsRoot = panel; Callbacks = callbacks
          Dispose = dispose; Pointer = Pointer(); X = 0; Y = 0; Pressed = false
          Frame = Framebuffer.create width (int (currentHeight chrome)) theme.Bg })

let create width initialUrl =
    createWithFonts width initialUrl (NotoSans.regular ()) (NotoSans.bold ())

let private layout state =
    let root = if state.Model.Settings then state.SettingsRoot else state.Root
    Wisp.Host.layoutRoot root state.Model.Width (height state)
    root

// The surface has its own alternating buffers. The retained chrome pixels are
// valid until the next paint, including when only the document was damaged.
let paint state =
    if dirty state then
        let root = layout state
        if state.Frame.H <> height state then
            state.Frame <- Framebuffer.create state.Model.Width (height state) theme.Bg
        for cmd in root.Paint(0.0, 0.0) do Raster.dispatch state.Frame cmd
        state.Model.Dirty <- false
    state.Frame

let private key state code mods =
    let model = state.Model
    let cb = state.Callbacks
    let ctrl = mods &&& 0x11 <> 0
    let alt = mods &&& 0x44 <> 0
    let shift = mods &&& 0x22 <> 0
    let focused = Focus.currentId.Peek() <> 0
    let mutable used = true
    match code with
    | _ when (code = 38 && ctrl) || code = 64 -> settings model false; focusUrlBar model.Chrome
    | 20 when ctrl -> cb.OnNewTab()
    | 17 when ctrl -> cb.OnCloseTab model.Current.Id
    | 32 when ctrl -> cb.OnToggleBookmark()
    | 51 when ctrl -> cb.OnOpenSettings()
    | _ when (code = 19 && ctrl) || code = 63 -> cb.OnReload()
    | 105 when alt -> cb.OnBack()
    | 106 when alt -> cb.OnForward()
    | 15 when ctrl ->
        let n = model.Tabs.Count
        let mutable i = 0
        while model.Tabs.[i].Id <> model.Current.Id do i <- i + 1
        cb.OnSelectTab model.Tabs.[(i + (if shift then n - 1 else 1)) % n].Id
    | 1 when model.Settings || focused ->
        settings model false
        sync model
    | _ when focused || model.Settings -> Wisp.Host.dispatchKey (layout state) (uint32 code) true shift ctrl alt
    | _ -> used <- false
    if used then model.Dirty <- true
    used

let private cancel state =
    if state.Pressed then
        state.Pointer.Up(-1.0, -1.0)
        state.Pressed <- false
        state.Model.Dirty <- true
    state.Pointer.Cancel()
    if state.Model.Settings || Focus.currentId.Peek() <> 0 then
        settings state.Model false
        sync state.Model

/// RawSurface input, in window coordinates. Return false to forward to the
/// document. Clicking it can also clear focus and dirty the address bar.
let input state scalar mods =
    let model = state.Model
    match scalar >>> 24 with
    | 1 when scalar &&& 0x30000 <> 0 -> key state (scalar &&& 65535) mods
    | 1 -> Focus.currentId.Peek() <> 0 || model.Settings
    | 2 ->
        state.X <- scalar &&& 4095
        state.Y <- (scalar >>> 12) &&& 4095
        if state.Pressed then
            state.Pointer.Move(layout state, float state.X, float state.Y)
            model.Dirty <- true
        state.Pressed || state.Y < height state
    | 3 when scalar = 0x03010110 ->
        if state.Y < height state then
            Focus.blur ()
            state.Pressed <- true
            state.Pointer.Down(layout state, float state.X, float state.Y) |> ignore
            model.Dirty <- true
            true
        else cancel state; false
    | 3 when scalar = 0x03000110 ->
        let captured = state.Pressed
        if captured then
            state.Pressed <- false
            state.Pointer.Up(float state.X, float state.Y)
            model.Dirty <- true
        captured
    | 3 when scalar = 0x03010113 -> state.Callbacks.OnBack(); true
    | 3 when scalar = 0x03010114 -> state.Callbacks.OnForward(); true
    | 3 | 4 -> state.Y < height state
    | 5 when scalar = 0x05000000 -> cancel state; false
    | _ -> false

let dispose state =
    cancel state
    Wisp.Host.detachRoot state.Root
    Wisp.Host.detachRoot state.SettingsRoot
    state.Dispose()
