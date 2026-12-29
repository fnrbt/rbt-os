module DesktopResources

// ============================================================================
// Boot composition of the optional host services for the engine desktop.
//
// The boot parent reads the launch config and the clock once. Wiring moves the
// endpoints into the child, which then builds its own providers. The child
// holds only its own endpoints and copied config: never the network factory,
// fw_cfg or RTC access, or anything that could delegate more authority.
// ============================================================================

let private maxPrint = 4
let private maxTrust = 16384

/// Everything the child receives. An empty config grants nothing.
type private Inputs =
    { PadRx: RecvEndpoint                // 0 = no pad
      PadMask: int
      Shell: NtResources.Provider option
      Print: byte[]
      Trust: byte[]
      Http: byte[]
      Net: NetEndpoint option
      WallClock: int64 }

// Boot parent only: fw_cfg has one shared cursor. Absent, empty and oversized
// files all read as empty.
let private readConfig (name: string) (limit: int) : byte[] =
    let file = hvFwcfgFile name
    let size = file >>> 16
    if file = 0L || size <= 0L || size > int64 limit then Array.zeroCreate<byte> 0
    else
        fwcfgSel (int (file &&& 0xFFFFL))
        let data = Array.zeroCreate<byte> (int size)
        for i = 0 to data.Length - 1 do data.[i] <- byte (fwcfgByte ())
        data

// Boot fixture: a test launcher names the executable units (TCP principal, then
// resources principal) as two little-endian u16s. None = no file: the legacy
// unique-EXE mode. A malformed file is (0, 0), which names no unit, so it never
// falls back to legacy. It cannot change production: only the boot parent reads
// it, only under wire's engine-screen/profile 10 gate, and a boot without the
// file gets None.
let private readLaunches () : (struct (int * int)) option =
    let name = "opt/fsc/engine-launches"
    if hvFwcfgFile name = 0L then None
    else
        let data = readConfig name 4
        if data.Length <> 4 then Some (struct (0, 0))
        else
            let tcp = int data.[0] ||| (int data.[1] <<< 8)
            let resources = int data.[2] ||| (int data.[3] <<< 8)
            let valid u = u >= 0x1020 && u < 0x3fc0
            if valid tcp && valid resources && tcp <> resources then Some (struct (tcp, resources))
            else Some (struct (0, 0))

let private closePad (rx: RecvEndpoint) =
    if rx <> 0L<recvendpoint> then endpointCloseRecv rx |> ignore

// Runs in the child. Whoever takes the endpoint owns it, and it can be taken once.
let private webProvider (inputs: Inputs) : NtResources.Provider option =
    if Option.isNone inputs.Net then None
    else
        let mutable unclaimed = inputs.Net
        let take () =
            let endpoint = unclaimed
            unclaimed <- None
            endpoint
        let provider = WebLaunch.create inputs.Http take inputs.WallClock
        // Once WebLaunch has taken it, closing it is WebLaunch's job, even if it
        // then returned None. Otherwise it is still ours.
        match take () with
        | Some endpoint -> netCloseEndpoint endpoint
        | None -> ()
        provider

// Runs in the child, at most once: see childFactory.
let private build (inputs: Inputs) (foreground: unit -> int64) : NtResources.Grant =
    let pad =
        if inputs.PadRx = 0L<recvendpoint> then None
        else Some (PadProvider.create inputs.PadRx inputs.PadMask foreground)
    let trust =
        if inputs.Trust.Length = 0 then None
        else NtTrustBoot.create inputs.WallClock inputs.Trust |> Option.map NtTrustProvider.create
    let providers : NtResources.Providers =
        { Pad = pad
          Shell = inputs.Shell
          Print = PrintOutput.fromConfig inputs.Print
          Trust = trust
          Web = webProvider inputs }
    NtResources.create providers

// A separate function, so that the closure copied into the child can hold
// nothing but its inputs and its own one-shot state.
let private childFactory (inputs: Inputs) : (unit -> int64) -> NtResources.Grant =
    NtResources.singleUse (fun foreground -> build inputs foreground)

/// Call once in the boot parent; it takes ownership of the gamepad endpoint.
/// Returns the launch units (see readLaunches) and the child wiring function.
/// That function makes one attempt to wire one child, and is None if that child has
/// no authority. Every later or re-entrant call is None, whatever its identity.
/// The factory it returns also builds only once.
/// Home is granted only through an explicitly supplied callback.
let wire (profile: int) (network: WebFactory) (gamepadInput: struct (RecvEndpoint * int))
         (home: (ProcIdentity -> NtResources.Provider option) option)
         : (struct (int * int)) option * (ProcIdentity -> ((unit -> int64) -> NtResources.Grant) option) =
    let struct (padRx, padMask) = gamepadInput
    if profile <> 10 || fwcfgFind "opt/fsc/engine-screen" = 0 then
        closePad padRx
        None, (fun _ -> None)
    else
        let launches = readLaunches ()
        // Malformed config counts as absent.
        let print =
            let config = readConfig "opt/fsc/engine-print" maxPrint
            if PrintOutput.isEnabled config then config else Array.zeroCreate<byte> 0
        let trust = readConfig "opt/fsc/engine-trust" maxTrust
        let http =
            if not (netWebFactoryValid network) then Array.zeroCreate<byte> 0
            else
                // WebLaunch.create validates again in the child. This check must stay:
                // without it a malformed config would be delegated an endpoint, and
                // the child cannot hold the factory to delegate one later.
                let config = readConfig "opt/fsc/engine-http" WebConfig.maxConfig
                if Option.isSome (WebConfig.parse config) then config else Array.zeroCreate<byte> 0
        let wallClock =
            if trust.Length > 0 || http.Length > 0 then Rtc.bootClock (ioPortOf 0x70) else 0L
        let padValid = padRx <> 0L<recvendpoint> && padMask >= 1 && padMask <= 15
        if not padValid then closePad padRx
        // Claimed before anything is delegated or any callback runs.
        let wireChild = NtResources.once (fun child ->
            // The pad moves before the Home callback runs, so a failure there
            // cannot strand it in this parent.
            let pad =
                if not padValid then 0L<recvendpoint>
                else endpointMoveRecv padRx child false
            // A failed move leaves the original with this parent.
            if padValid && pad = 0L<recvendpoint> then closePad padRx
            let shell =
                match home with
                | Some delegateHome -> delegateHome child
                | None -> None
            let net =
                if http.Length = 0 then None
                else
                    let endpoint = netWebDelegate network child
                    if netEndpointValid endpoint then Some endpoint else None
            if pad = 0L<recvendpoint> && Option.isNone shell && Option.isNone net
               && print.Length = 0 && trust.Length = 0 then None
            else
                Some (childFactory
                        { PadRx = pad
                          PadMask = padMask
                          Shell = shell
                          Print = print
                          Trust = trust
                          Http = http
                          Net = net
                          WallClock = wallClock }))
        launches, wireChild
