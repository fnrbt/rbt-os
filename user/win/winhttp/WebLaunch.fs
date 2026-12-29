/// The Web provider of one launch, from its trusted config. An https origin gets a private trust
/// grant in the config's one root, which lives exactly as long as the provider.
module WebLaunch

let private withTrust (config: WebConfig.Config) (delegateEndpoint: unit -> NetEndpoint option)
                      (trust: NtTrust.Grant option) : NtResources.Provider option =
    let withdraw () =
        match trust with
        | Some grant -> NtTrust.revoke grant
        | None -> ()
    let mutable keep = false
    try
        match delegateEndpoint () with
        | None -> None
        | Some endpoint ->
            // WebGrant owns the endpoint from here on, even if it refuses.
            match WebGrant.create endpoint config.Secure config.Host config.Ip config.Port trust with
            | None -> None
            | Some web ->
                // Trust goes first, so that nothing is served while the connections close.
                let provider : NtResources.Provider =
                    { Call = web.Call
                      Close = fun () ->
                          withdraw ()
                          web.Close () }
                keep <- true
                Some provider
    finally
        // Refused or failed: the trust must not outlive this launch.
        if not keep then withdraw ()

/// None if the config is malformed, its root is not usable at this time, or there is no endpoint.
/// delegateEndpoint is called at most once, and only after the config and root are accepted.
/// wallClock is the UTC time of boot in Unix milliseconds; http does not need it.
let create (config: byte[]) (delegateEndpoint: unit -> NetEndpoint option) (wallClock: int64)
           : NtResources.Provider option =
    match WebConfig.parse config with
    | None -> None
    | Some parsed when not parsed.Secure -> withTrust parsed delegateEndpoint None
    | Some parsed ->
        match NtTrustBoot.create wallClock parsed.Roots.[0] with
        | None -> None
        | trust -> withTrust parsed delegateEndpoint trust
