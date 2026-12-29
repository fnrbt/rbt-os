module MachinesLinux

// Machines provider for System Linux and the private Linux machines.
//
// Everything here runs in the parent, which alone holds the store and the VM
// hook. A snapshot reads the store and asks whether private machines marked
// Running still are. It never wakes System Linux.
// Every callback looks its machine up again and stops if the generation has
// changed, so a kept action or entry cannot act on a replacement.
//
// LinuxCompartments stays qualified: its Ok would hide Result's.

open MachineProtocol

[<Literal>]
let private Changed = "This machine has changed. Try again."
[<Literal>]
let private Offline = "System Linux is not available."

let private textField (key: string) (label: string) (value: string) (min: int) (max: int) : Field =
    { Key = key; Label = label; Kind = Text; Value = value; Choices = [||]; Min = min; Max = max }

let private toggleField (key: string) (label: string) (on: bool) : Field =
    { Key = key; Label = label; Kind = Toggle; Value = (if on then "1" else "0")
      Choices = [||]; Min = 0; Max = 1 }

let private choiceField (key: string) (label: string) (value: string) (choices: string[]) : Field =
    { Key = key; Label = label; Kind = Choice; Value = value; Choices = choices; Min = 0; Max = 0 }

let private newAction (section: string) (label: string) (detail: string) (destructive: bool) (fields: Field[])
                      (invoke: string[] -> Result<string, string>) : Action =
    { Label = label; Detail = detail; Section = section; Destructive = destructive; Fields = fields; Invoke = invoke }

let private failed (reason: string) : Result<string, string> =
    Error (LinuxCompartments.systemLinuxErrorText reason)

let private report (result: LinuxCompartments.LrResult<'T>) (status: string) : Result<string, string> =
    match result with
    | LinuxCompartments.Ok _ -> Ok status
    | LinuxCompartments.Err reason -> failed reason

let private current (store: LinuxCompartments.Store) (id: string) (generation: int)
                    : LinuxCompartments.CompartmentSpec option =
    match LinuxCompartments.getCompartment store id with
    | Some live when live.Generation = generation -> Some live
    | _ -> None

let private counted (count: int) (noun: string) : string =
    string count + " " + noun + (if count = 1 then "" else "s")

// ---- Private machines -------------------------------------------------------

let private modeText (mode: LinuxCompartments.RuntimeMode) : string =
    match mode with
    | LinuxCompartments.SystemLinux -> "System"
    | LinuxCompartments.Persistent -> "Persistent"
    | LinuxCompartments.Ephemeral -> "Disposable"

let private stateText (state: LinuxCompartments.CompartmentState) : string =
    match state with
    | LinuxCompartments.Stopped -> "Stopped"
    | LinuxCompartments.Starting -> "Starting"
    | LinuxCompartments.Running -> "Running"
    | LinuxCompartments.Stopping -> "Stopping"
    | LinuxCompartments.RolledBack -> "Rolled back"
    | LinuxCompartments.Faulted -> "Faulted"

let private grantText (grant: LinuxCompartments.VfsGrantEntry) : string =
    grant.Path + (if grant.ReadOnly then " (read-only)" else " (writable)")

/// The store records policy, but a private VM is started with only a display
/// and, if persistent, its disk. Say so rather than imply a connection.
let private privateDetail (c: LinuxCompartments.CompartmentSpec) : string =
    let mutable folders : string = ""
    for i = 0 to c.VfsGrants.Length - 1 do
        folders <- folders + (if i = 0 then "" else ", ") + grantText c.VfsGrants.[i]
    "Saved policy: network " + LinuxCompartments.netPolicyToString c.NetPolicy
    + "; folders " + (if folders = "" then "none" else folders)
    + "; Nix " + (if c.ShareNix then counted c.Toolchains.Length "toolchain" else "off")
    + "; audio " + (if c.Audio then "allowed" else "off")
    + "; clipboard " + (if c.Clipboard then "allowed" else "off")
    + ". None of these is connected yet: this machine gets only a display"
    + (if c.Mode = LinuxCompartments.Persistent then " and its own disk." else ".")

/// Selected toolchains which System Linux has not fetched.
let private pendingToolchains (store: LinuxCompartments.Store) (c: LinuxCompartments.CompartmentSpec) : string[] =
    let pending : ResizeArray<string> = ResizeArray<string>()
    if c.ShareNix then
        for i = 0 to c.Toolchains.Length - 1 do
            match LinuxCompartments.findToolchain store c.Toolchains.[i] with
            | Some t when t.CacheStatus <> LinuxCompartments.Cached -> pending.Add t.Id
            | _ -> ()
    pending.ToArray()

/// Granting a folder again changes its access instead of adding a second grant.
let private folderTag (c: LinuxCompartments.CompartmentSpec) (path: string) : string =
    let mutable tag : string = ""
    for i = 0 to c.VfsGrants.Length - 1 do
        if c.VfsGrants.[i].Path = path then tag <- c.VfsGrants.[i].Tag
    let mutable next : int = 1
    while tag = "" do
        let candidate : string = "g" + string next
        let mutable used : bool = false
        for i = 0 to c.VfsGrants.Length - 1 do
            if c.VfsGrants.[i].Tag = candidate then used <- true
        if used then next <- next + 1 else tag <- candidate
    tag

let private privateActions (store: LinuxCompartments.Store) (hook: LinuxCompartments.SystemLinuxHook option)
                           (c: LinuxCompartments.CompartmentSpec) : Action[] =
    let id : string = c.Id
    let generation : int = c.Generation
    let running : bool = c.State = LinuxCompartments.Running
    let persistent : bool = c.Mode = LinuxCompartments.Persistent
    let actions : ResizeArray<Action> = ResizeArray<Action>()
    let add (section: string) (label: string) (detail: string) (destructive: bool) (fields: Field[])
            (run: LinuxCompartments.CompartmentSpec -> string[] -> Result<string, string>) : unit =
        actions.Add (newAction section label detail destructive fields (fun values ->
            match current store id generation with
            | Some live -> run live values
            | None -> Error Changed))

    if running then
        add "Overview" "Stop"
            (if persistent then "Shuts the machine down. Its disk is kept."
             else "Erases this machine's session and removes its folder access.")
            (not persistent) [||]
            (fun _ _ -> report (LinuxCompartments.stopVm store hook id) "Machine stopped.")
    else
        add "Overview" "Start""Starts this machine's Linux session." false [||]
            (fun _ _ -> report (LinuxCompartments.startVm store hook id) "Machine started.")
    add "Storage" "Roll back"
        (if persistent then "Stops the machine and discards the changes on its disk."
         else "Stops the machine, erases its session and removes its folder access.")
        true [||]
        (fun _ _ -> report (LinuxCompartments.rollbackVm store hook id) "Machine rolled back.")

    add "Overview" "Change mark""The label and color on this machine's title bars. Stop the machine first." false
        [| textField "label" "Label" c.Marking.Label 1 32
           textField "color" "Color (0xRRGGBB)" (LinuxCompartments.uint32ToHex6 c.Marking.AccentRgb) 6 8 |]
        (fun live values ->
            // The hypervisor refuses to reopen a running machine under another mark.
            if live.State = LinuxCompartments.Running then Error "Stop the machine before changing its mark."
            else
                report (LinuxCompartments.dispatchArgs store "set_marking" [| id; values.[0]; values.[1]; "true" |])
                       "Mark changed.")

    let toolchains : LinuxCompartments.ToolchainSpec[] = LinuxCompartments.listToolchains store
    let toolFields : Field[] =
        Array.init (toolchains.Length + 1) (fun i ->
            if i = 0 then toggleField "share_nix" "Share Nix" c.ShareNix
            else
                let t : LinuxCompartments.ToolchainSpec = toolchains.[i - 1]
                let mutable selected : bool = false
                for j = 0 to c.Toolchains.Length - 1 do
                    if c.Toolchains.[j] = t.Id then selected <- true
                let cached : string = if t.CacheStatus = LinuxCompartments.Cached then "fetched" else "not fetched"
                toggleField t.Id (t.DisplayName + " " + t.Version + " (" + string t.ApproxSizeMb + " MB, " + cached + ")") selected)
    add "Tools" "Toolchains""Chooses the read-only Nix toolchains for this machine." false toolFields
        (fun _ values ->
            let mutable selected : string = ""
            for i = 0 to toolchains.Length - 1 do
                if values.[i + 1] = "1" then
                    selected <- selected + (if selected = "" then "" else ",") + toolchains.[i].Id
            report (LinuxCompartments.dispatchArgs store "set_toolchains" [| id; values.[0]; selected |]) "Toolchains saved.")
    let waiting : int = (pendingToolchains store c).Length
    if waiting > 0 then
        add "Tools" "Sync toolchains"("Fetches " + counted waiting "selected toolchain" + " with System Linux.") false [||]
            (fun live _ ->
                match hook with
                | None -> Error Offline
                | Some system ->
                    let pending : string[] = pendingToolchains store live
                    // An empty list would mean every toolchain in the catalog.
                    if pending.Length = 0 then Ok "Toolchains are up to date."
                    else
                        match LinuxCompartments.syncNixClosuresLive store system pending with
                        | LinuxCompartments.Ok synced -> Ok (counted synced.Length "toolchain" + " fetched.")
                        | LinuxCompartments.Err reason -> failed reason)

    let policy, hosts =
        match c.NetPolicy with
        | LinuxCompartments.Off -> "off", ""
        | LinuxCompartments.Full -> "full", ""
        | LinuxCompartments.Allowlist _ ->
            "allowlist", (LinuxCompartments.netPolicyToString c.NetPolicy).Substring(10)
    add "Permissions" "Network policy""Saved for this machine. No network is connected to it yet." false
        [| choiceField "policy" "Policy" policy [| "off"; "allowlist"; "full" |]
           textField "hosts" "Allowed hosts, separated by commas" hosts 0 4096 |]
        (fun _ values ->
            let wanted : string = if values.[0] = "allowlist" then "allowlist:" + values.[1] else values.[0]
            report (LinuxCompartments.dispatchArgs store "set_net" [| id; wanted |]) "Network policy saved.")
    add "Permissions" "Audio and clipboard""Saved for this machine. Neither is connected to it yet." false
        [| toggleField "audio" "Allow audio" c.Audio
           toggleField "clipboard" "Allow clipboard" c.Clipboard |]
        (fun _ values ->
            match LinuxCompartments.setAudio store id (values.[0] = "1") with
            | LinuxCompartments.Err reason -> failed reason
            | LinuxCompartments.Ok _ ->
                report (LinuxCompartments.setClipboard store id (values.[1] = "1")) "Audio and clipboard preferences saved.")

    add "Permissions" "Allow folder""Saved for this machine. Folders are not connected to it yet." false
        [| textField "path" "Folder" "" 1 256
           toggleField "writable" "Writable" false |]
        (fun live values ->
            let access : string = if values.[1] = "1" then "rw" else "ro"
            report (LinuxCompartments.dispatchArgs store "grant_vfs" [| id; folderTag live values.[0]; values.[0]; access |])
                   ("Allowed " + values.[0] + "."))
    for i = 0 to c.VfsGrants.Length - 1 do
        let grant : LinuxCompartments.VfsGrantEntry = c.VfsGrants.[i]
        add "Permissions" ("Remove "+ grant.Path) ("Revokes " + grantText grant + ".") true [||]
            (fun _ _ -> report (LinuxCompartments.revokeVfs store id grant.Tag) ("Removed " + grant.Path + "."))

    if not running then
        add "Storage" "Delete""Removes this machine and its saved policy." true [||]
            (fun _ _ -> report (LinuxCompartments.deleteCompartment store id) "Machine deleted.")
    actions.ToArray()

let private privateInstance (store: LinuxCompartments.Store) (hook: LinuxCompartments.SystemLinuxHook option)
                            (c: LinuxCompartments.CompartmentSpec) : Instance =
    let id : string = c.Id
    let generation : int = c.Generation
    // No agent runs in a private guest, so its one entry is the guest's own init.
    let session : Entry =
        { Id = "session"
          Label = "Linux session"
          Detail = "Runs inside this machine only."
          Pinnable = true
          Open = fun () ->
              // Finding that the machine has exited may revoke its grants, which
              // makes this entry stale, so check the generation afterwards.
              LinuxCompartments.refreshVmState store hook id |> ignore
              match current store id generation with
              | None -> Error Changed
              | Some _ -> report (LinuxCompartments.startVm store hook id) "Linux session opened." }
    { Id = id
      Generation = int64 generation
      Label = c.Name
      Mode = modeText c.Mode
      State = stateText c.State
      Mark = c.Marking.Label + " " + LinuxCompartments.uint32ToHex6 c.Marking.AccentRgb
      Detail = privateDetail c
      Actions = privateActions store hook c
      Entries = [| session |] }

// ---- System Linux -----------------------------------------------------------

let private hasProfile (store: LinuxCompartments.Store) (appId: string) (profileId: string) : bool =
    let mutable found : bool = false
    if store.FlatpaksLive then
        for i = 0 to store.Flatpaks.Length - 1 do
            if store.Flatpaks.[i].AppId = appId then
                let profiles : LinuxCompartments.FlatpakProfile[] = store.Flatpaks.[i].Profiles
                for j = 0 to profiles.Length - 1 do
                    if profiles.[j].ProfileId = profileId then found <- true
    found

let private flatpakEntry (store: LinuxCompartments.Store) (hook: LinuxCompartments.SystemLinuxHook option)
                         (generation: int) (app: LinuxCompartments.FlatpakApp)
                         (profile: LinuxCompartments.FlatpakProfile) : Entry =
    let appId : string = app.AppId
    let profileId : string = profile.ProfileId
    let label : string =
        if profileId = "default" then app.DisplayName
        else app.DisplayName + " (" + profile.DisplayName + ")"
    { Id = appId + "/" + profileId
      Label = label
      Detail = appId + ", profile " + profileId + ", opened " + counted profile.LaunchCount "time"
      Pinnable = true
      Open = fun () ->
          match current store LinuxCompartments.SystemLinuxId generation, hook with
          | None, _ -> Error Changed
          | Some _, _ when not (hasProfile store appId profileId) -> Error Changed
          | Some _, None -> Error Offline
          | Some _, Some system ->
              report (LinuxCompartments.launchFlatpakLive store system appId profileId) ("Opened " + label + ".") }

let private profileActions (store: LinuxCompartments.Store) (generation: int)
                           (app: LinuxCompartments.FlatpakApp) : Action[] =
    let appId : string = app.AppId
    let guarded (profileId: string) (run: unit -> Result<string, string>) : Result<string, string> =
        match current store LinuxCompartments.SystemLinuxId generation with
        | Some _ when hasProfile store appId profileId -> run ()
        | _ -> Error Changed
    let mutable next : int = 2
    while hasProfile store appId ("profile-" + string next) do next <- next + 1
    let profileIds : string[] = Array.init app.Profiles.Length (fun i -> app.Profiles.[i].ProfileId)
    [| newAction "Applications" ("New profile for " + app.DisplayName) "Adds a separate profile for this app." false
           [| textField "id" "Profile ID" ("profile-" + string next) 1 32
              textField "name" "Name" ("Profile " + string next) 1 32 |]
           (fun values ->
               guarded profileIds.[0] (fun () ->
                   report (LinuxCompartments.newFlatpakProfile store appId values.[0] values.[1])
                          ("Created profile " + values.[1] + ".")))
       newAction "Applications" ("Reset profile of " + app.DisplayName)
           "Clears the access and launch history kept here. Data inside the app is not erased." true
           [| choiceField "profile" "Profile" profileIds.[0] profileIds |]
           (fun values ->
               guarded values.[0] (fun () ->
                   report (LinuxCompartments.resetFlatpakProfile store appId values.[0])
                          ("Reset profile " + values.[0] + "."))) |]

let private systemInstance (store: LinuxCompartments.Store) (hook: LinuxCompartments.SystemLinuxHook option)
                           (c: LinuxCompartments.CompartmentSpec) : Instance =
    let actions : ResizeArray<Action> = ResizeArray<Action>()
    let entries : ResizeArray<Entry> = ResizeArray<Entry>()
    // Until a refresh the store holds only samples, which must not be offered.
    if store.FlatpaksLive then
        for i = 0 to store.Flatpaks.Length - 1 do
            let app : LinuxCompartments.FlatpakApp = store.Flatpaks.[i]
            for j = 0 to app.Profiles.Length - 1 do
                entries.Add (flatpakEntry store hook c.Generation app app.Profiles.[j])
            if app.Profiles.Length > 0 then
                let items : Action[] = profileActions store c.Generation app
                for j = 0 to items.Length - 1 do actions.Add items.[j]
    { Id = c.Id
      Generation = int64 c.Generation
      Label = "System Linux"
      Mode = modeText c.Mode
      // The store does not know whether the shared VM is up, and asking wakes it.
      State = if Option.isSome hook then "On demand" else "Unavailable"
      Mark = c.Marking.Label + " " + LinuxCompartments.uint32ToHex6 c.Marking.AccentRgb
      Detail =
        if Option.isNone hook then Offline
        elif store.FlatpaksLive then "Shared by Flatpak apps and Podman. Starts when an app needs it."
        else "Shared by Flatpak apps and Podman. Use Refresh Flatpaks to list installed apps."
      Actions = actions.ToArray()
      Entries = entries.ToArray() }

// ---- Provider ---------------------------------------------------------------

let private createAction (store: LinuxCompartments.Store) (label: string) (detail: string)
                         (operation: string) (prefix: string) (markPrefix: string) (accent: uint32) : Action =
    let mutable next : int = 1
    while Option.isSome (LinuxCompartments.getCompartment store (prefix + string next)) do next <- next + 1
    let id : string = prefix + string next
    newAction "New" label detail false
        [| textField "id" "ID" id 1 48
           textField "name" "Name" id 1 48
           textField "label" "Mark" (markPrefix + string next) 1 32
           textField "color" "Mark color (0xRRGGBB)" (LinuxCompartments.uint32ToHex6 accent) 6 8 |]
        (fun values ->
            report (LinuxCompartments.dispatchArgs store operation
                        [| values.[0]; values.[1]; values.[2]; values.[3]; "true"; "core-cli" |])
                   ("Created " + values.[1] + "."))

let create (store: LinuxCompartments.Store) (hook: LinuxCompartments.SystemLinuxHook option)
           (openContainers: unit -> bool) : Provider =
    { Label = "Linux"
      Actions = fun () ->
          [| createAction store "New persistent machine" "Keeps its disk between sessions. It can start only if this system has a disk for its ID."
                 "create_persistent" "persist-" "PERSIST-" LinuxCompartments.DefaultPersistentAccent
             createAction store "New disposable machine" "Erased whenever it stops."
                 "create_ephemeral" "temp-" "TEMP-" LinuxCompartments.DefaultEphemeralAccent
             newAction "Applications" "Refresh Flatpaks""Starts System Linux if needed and lists its installed apps." false [||]
                 (fun _ ->
                     match hook with
                     | None -> Error Offline
                     | Some system ->
                         match LinuxCompartments.refreshFlatpaks store system with
                         | LinuxCompartments.Ok count -> Ok (counted count "Flatpak app" + " installed.")
                         | LinuxCompartments.Err reason -> failed reason)
             newAction "Tools" "Open Containers""Manages Podman containers in their own window." false [||]
                 (fun _ -> if openContainers () then Ok "Containers opened." else Error "Containers could not be opened.") |]
      Instances = fun () ->
          let machines : LinuxCompartments.CompartmentSpec[] = LinuxCompartments.listCompartments store
          Array.init machines.Length (fun i ->
              if machines.[i].Mode = LinuxCompartments.SystemLinux then systemInstance store hook machines.[i]
              else
                  match LinuxCompartments.refreshVmState store hook machines.[i].Id with
                  | Some live -> privateInstance store hook live
                  | None -> privateInstance store hook machines.[i]) }
