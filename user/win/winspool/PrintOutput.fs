module PrintOutput

// ============================================================================
// Print output to the console, for launches whose trusted boot config opts in.
//
// Each launch can print one job of at most 96 bytes. The job stays in the
// grant's mailbox until the provider closes, then appears as one line of hex,
// so the guest's bytes can never forge log text.
// ============================================================================

// The hex line must fit one line-atomic console write.
let private maxOutput = 96

/// Exactly the four ASCII bytes "RAW1".
let internal isEnabled (config: byte[]) =
    config.Length = 4 &&
    config.[0] = 0x52uy && config.[1] = 0x41uy &&
    config.[2] = 0x57uy && config.[3] = 0x31uy

let private report (output: byte[]) =
    putS "PRINT-DATA "
    for i = 0 to output.Length - 1 do putx8 (int output.[i])
    putS "\n"

/// None unless the config opts in. The config must come from trusted boot data,
/// never from the guest.
let fromConfig (config: byte[]) : NtResources.Provider option =
    if not (isEnabled config) then None
    else
        let provider, take = PrintGrant.create maxOutput
        // Close first, so that no later commit can refill the mailbox. Taking
        // empties it, so a repeated Close prints nothing.
        let close () =
            provider.Close ()
            match take () with
            | Some output -> report output
            | None -> ()
        let wrapped : NtResources.Provider = { Call = provider.Call; Close = close }
        Some wrapped
