/// Which Linux VM may hold scoped document and clipboard authority, how it is
/// displayed, and where each endpoint goes. Pure: it neither uses, moves nor
/// closes an endpoint.
module LinuxExchange

/// Facts about one launch, all stated by the host and never by the guest. The
/// names are compared to refuse a launch; they never look up an endpoint.
type Profile =
    { /// The host opted this launch in to the exchange.
      OptedIn: bool
      /// The component the host opted in, and the machine about to run.
      Target: string
      Machine: string
      /// An isolated component, not System Linux or an ephemeral VM.
      Component: bool
      Appliance: bool
      /// Selects an appliance's window; empty for every other launch.
      Presentation: string
      Session: bool
      X11: bool
      /// The guest's virtual display mode. Zero means none: a Wayland window instead.
      GpuMode: int
      /// The virtio-MMIO profile that carries the portal's vsock.
      Transport: bool
      Managed: bool
      MaxBoots: int
      Repeats: int
      /// The launch runs the clipboard agent instead of using the portal's.
      Agent: bool }

/// A guest agent's endpoint. Server is None until a supervisor is bound to it.
type Agent<'Server> =
    { /// One-shot offers and approved pastes only, with no other agent role.
      ExplicitPaste: bool
      Server: 'Server option }

/// The one consumer of the launch's graphics port, without its clipboard lane.
[<RequireQualifiedAccess>]
type Display<'Graphics> =
    /// The virtual GPU. The guest gets no Wayland listener.
    | Gpu of 'Graphics
    /// The dedicated Wayland bridge. The guest gets no virtual GPU.
    | Window of 'Graphics

/// Every endpoint a scoped VM receives. Exactly one of PastePort and Agent is Some.
type Route<'Graphics, 'Documents, 'Paste, 'Server> =
    { Display: Display<'Graphics>
      Documents: 'Documents
      PastePort: 'Paste option
      Agent: 'Server option }

// A single boot of a host-named, single-application component on a dedicated desktop.
let private eligible (p: Profile) : bool =
    p.OptedIn && p.Component && p.Target.Length <> 0 && p.Machine = p.Target &&
    not p.Appliance && p.Presentation.Length = 0 && not p.Managed &&
    p.Session && p.Transport &&
    p.MaxBoots = 1 && p.Repeats = 1

// X11 and the agent come together, and only with a virtual GPU.
let private display (p: Profile) (graphics: 'Graphics option) : Display<'Graphics> option =
    match graphics with
    | Some port when p.GpuMode > 0 && p.X11 = p.Agent -> Some (Display.Gpu port)
    | Some port when p.GpuMode = 0 && not p.X11 && not p.Agent -> Some (Display.Window port)
    | _ -> None

/// Route exactly the supplied endpoints, or refuse the launch. Graphics and
/// documents are required, with one clipboard route: a supervised agent if the
/// launch runs one, otherwise the portal's own lane. Supplying both, or the wrong
/// one, is refused.
let route
    (profile: Profile)
    (graphics: 'Graphics option)
    (documents: 'Documents option)
    (paste: 'Paste option)
    (agent: Agent<'Server> option)
    : Route<'Graphics, 'Documents, 'Paste, 'Server> option =
    if not (eligible profile) then None
    else
        match display profile graphics, documents, paste, agent with
        | Some shown, Some files, Some _, None when not profile.Agent ->
            Some { Display = shown; Documents = files; PastePort = paste; Agent = None }
        | Some shown, Some files, None, Some a when profile.Agent && a.ExplicitPaste && a.Server.IsSome ->
            Some { Display = shown; Documents = files; PastePort = None; Agent = a.Server }
        | _ -> None

/// Every vsock port a scoped VM may connect to, given the two port numbers.
let listenPorts (wayland: uint32) (portal: uint32) (display: Display<'Graphics>) : uint32[] =
    match display with
    | Display.Gpu _ -> [| portal |]
    | Display.Window _ -> [| wayland; portal |]
