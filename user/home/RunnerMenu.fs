module RunnerMenu

// Launcher entries backed by app runners, shared by both Homes. A Home sees
// catalog facts and closures only; the media format and its provider stay here.

/// (app id, label, media). Whoever holds the array owns one reference to each.
type Media = string * string * FrozenBuf

type Entry =
    { Info: AppManager.ProfileInfo
      /// Width, height, window. On Err the caller still closes the window.
      Launch: int -> int -> GpuPort -> AppRunner.ArResult<ProcIdentity>
      /// Erase the entry's profile. True once it is empty and can launch again.
      /// None if this entry has no permission to reset anything.
      Reset: (unit -> bool) option }

/// One successfully installed medium. Its lifecycle closures are used only through
/// pump, addRequests and close below.
type Provider =
    { Manifest: AppRunner.AppManifest
      /// For managing the app's profiles and workers. Never close it directly, and do
      /// not use it once the menu is closed.
      Host: NtRunner.Provider
      Pump: unit -> unit
      AddRequests: ResizeArray<Event> -> unit
      /// Stops every worker, with a bounded wait for each.
      Close: unit -> unit
      /// After Close: wait for any worker still stopping, then free its lease.
      Join: unit -> unit }

type Menu =
    { Entries: Entry[]
      Providers: Provider[]
      mutable Closed: bool }

// Home reserves catalog slots for this many media, with two entries each.
[<Literal>]
let private MaxMedia = 8

let private buffer (item: Media) =
    let (_, _, data) = item
    data

/// Drop the caller's own references.
let release (media: Media[]) =
    for i = 0 to media.Length - 1 do bufFrozenRelease (buffer media.[i])

/// Boot parent only. The caller releases the result.
let load () : Media[] =
    let media = NtCatalog.load ()
    if media.Length <= MaxMedia then media
    else
        for i = MaxMedia to media.Length - 1 do bufFrozenRelease (buffer media.[i])
        Array.sub media 0 MaxMedia

/// Cancel shares which the child has not taken. Harmless if there are none.
let reclaim (media: Media[]) (child: ProcIdentity) =
    for i = 0 to media.Length - 1 do bufFrozenReclaim (buffer media.[i]) child

/// Offer every grant to a child being wired, or none of them.
let share (media: Media[]) (child: ProcIdentity) : bool =
    let mutable count = 0
    while count < media.Length && bufFrozenShare (buffer media.[count]) child do
        count <- count + 1
    if count = media.Length then true
    else
        for i = 0 to count - 1 do bufFrozenReclaim (buffer media.[i]) child
        false

/// In the child: accept every shared grant, or keep none of them.
let take (media: Media[]) : bool =
    let mutable count = 0
    while count < media.Length && bufFrozenTake (buffer media.[count]) do
        count <- count + 1
    if count = media.Length then true
    else
        for i = 0 to count - 1 do bufFrozenRelease (buffer media.[i])
        false

// The app has one durable profile with no capabilities and network off. Its only
// grant is a window factory, passed to each launch as an explicit GpuPort.
let private register (reg: AppRunner.Registry<GpuPort, ProcIdentity>) runner (manifest: AppRunner.AppManifest) appId =
    match AppRunner.registerApp reg runner manifest with
    | AppRunner.Err e -> AppRunner.Err e
    | AppRunner.Ok _ ->
        match AppRunner.createProfileWithPolicy reg appId "default" "Default" [||] "off" with
        | AppRunner.Ok _ -> AppRunner.Ok ()
        | AppRunner.Err e ->
            // Do not leave an app registered against a closed provider.
            AppRunner.uninstallApp reg appId |> ignore
            AppRunner.Err e

/// The reset itself wipes and re-arms the existing storage binding, so never bind
/// again here. False if the reset failed or the storage is not ready afterwards.
let private resetDefault (reg: AppRunner.Registry<GpuPort, ProcIdentity>) (provider: NtRunner.Provider) (appId: string) : bool =
    match AppRunner.resetProfile reg appId "default" with
    | AppRunner.Ok _ -> NtRunner.profileReady provider "default"
    | AppRunner.Err e ->
        putS "[HOME] cannot reset "; putS appId; putS ": "; putS e; nl ()
        false

let private entry id label launch reset : Entry =
    { Info = { Id = id; Label = label; Badge = "NT"; DefaultW = 1024; DefaultH = 768; WindowFactory = true }
      Launch = launch
      Reset = reset }

/// Media is borrowed: hold it until close returns. A medium that cannot be
/// installed is logged and left out. Pass only a durable pool, and keep it open
/// until close returns. Without durable storage only the fresh entry is offered:
/// a private profile must never run on temporary storage.
/// wallClock is Unix time at boot in milliseconds.
/// wireFor is asked once per medium, by its grant and never by its name, for the
/// wire that gives private launches of its default profile additional grants. None
/// gives none, and no other profile of the app ever gets them.
let installWithGrants (wireFor: FrozenBuf -> NtRunner.LaunchWire option)
                      (gate: Ring3Gate) (wallClock: int64) (media: Media[])
                      (reg: AppRunner.Registry<GpuPort, ProcIdentity>) (pool: BlockPool.Catalog option) : Menu =
    let items = ResizeArray<Entry>()
    let providers = ResizeArray<Provider>()
    for i = 0 to media.Length - 1 do
        let (appId, label, data) = media.[i]
        let manifest = NtRunner.manifest appId label
        let provider = NtRunner.createForProfile gate wallClock data manifest "default" (wireFor data)
        match register reg (NtRunner.runner provider) manifest appId with
        | AppRunner.Ok _ ->
            providers.Add
                { Manifest = manifest
                  Host = provider
                  Pump = (fun () -> NtRunner.pump provider)
                  AddRequests = (fun events -> NtRunner.addRequests provider events)
                  Close = (fun () -> NtRunner.close provider)
                  Join = (fun () ->
                      NtRunner.iterLive (fun pid -> Proc.waitRetired pid deadlineNever |> ignore) provider
                      NtRunner.pump provider) }
            let durable =
                match pool with
                | Some cat -> NtRunner.bindProfile provider reg cat appId "default"
                | None -> false
            if durable then
                items.Add (entry appId label
                               (fun w h window -> AppRunner.launch reg appId "default" w h window)
                               (Some (fun () -> resetDefault reg provider appId)))
            else
                putS "[HOME] no durable profile for "; putS appId; putS "; fresh only\n"
            // '/' is not legal in an app id, so this cannot match another app.
            items.Add (entry (appId + "/fresh") ("Fresh " + label)
                           (fun w h window -> AppRunner.launchDisposable reg appId "default" w h window)
                           None)
        | AppRunner.Err e ->
            NtRunner.close provider
            putS "[HOME] cannot install "; putS appId; putS ": "; putS e; nl ()
    { Entries = items.ToArray(); Providers = providers.ToArray(); Closed = false }

/// As installWithGrants, with no additional grants for any medium.
let install (gate: Ring3Gate) (wallClock: int64) (media: Media[])
            (reg: AppRunner.Registry<GpuPort, ProcIdentity>) (pool: BlockPool.Catalog option) : Menu =
    installWithGrants (fun _ -> None) gate wallClock media reg pool

/// Exact catalog ID.
let find (menu: Menu) (id: string) : Entry option =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < menu.Entries.Length do
        if menu.Entries.[i].Info.Id = id then found <- i
        i <- i + 1
    if found < 0 then None else Some menu.Entries.[found]

/// Nonblocking service and reaping of every provider.
let pump (menu: Menu) =
    if not menu.Closed then
        for i = 0 to menu.Providers.Length - 1 do menu.Providers.[i].Pump ()

/// Add the providers' current wake sources to an owner's event set.
let addRequests (menu: Menu) (events: ResizeArray<Event>) =
    if not menu.Closed then
        for i = 0 to menu.Providers.Length - 1 do menu.Providers.[i].AddRequests events

/// Idempotent. Only the owning provider ends its instances. On return every
/// worker has retired and every lease is freed, so the media may be released.
let close (menu: Menu) =
    if not menu.Closed then
        menu.Closed <- true
        for i = 0 to menu.Providers.Length - 1 do menu.Providers.[i].Close ()
        // Stop every provider before waiting without a bound on any of them.
        for i = 0 to menu.Providers.Length - 1 do menu.Providers.[i].Join ()
