/// The desktop of a native guest, on its own long-lived heap (NativeGuest's
/// window service). The supervisor keeps pumping the link in another proc, so
/// everything here may block.
module NativeDesktop

let private windowRole : Environment.Role = { Id = 20; Version = 1; Rights = 1 }

let private retireLimit = 10000L<ms>

let private fail (why: string) : bool =
    putS "[NATIVE-DESKTOP] FAIL "
    putS why
    nl ()
    false

// The adapter serves the display from its own proc. Retired is not asked again
// once it has returned true.
let private stopAdapter (adapter: Launch.Instance) : bool =
    adapter.Cancel ()
    let deadline = deadlineInMs retireLimit
    let mutable retired = adapter.Retired ()
    while not retired && not (deadlinePassed deadline) do
        syncUntil Never (deadlineInMs 1L<ms>) |> ignore
        retired <- adapter.Retired ()
    retired

let private runWindow (minter: RboMinter) (window: Wire.Channel<unit>)
                      (catalog: BlockPool.Catalog option) (generation: Wire.Transport option)
                      (render: Wire.Channel<unit> option) : bool =
    match WindowGuest.connect windowRole window with
    | None -> fail "window did not connect"
    | Some (display, width, height, adapter) ->
        // The adapter must be stopped whether or not the desktop ended cleanly.
        let finished = GuestDesktop.run minter display width height catalog generation render
        // Does nothing for a port that the desktop has already closed.
        gpuClosePort display
        let retired = stopAdapter adapter || fail "window adapter did not retire"
        (finished || fail "desktop did not end cleanly") && retired

/// Run the desktop until its user closes it. True means that it ended normally
/// and its window adapter has retired. Supplied storage must mount; it is never
/// formatted here. The caller keeps the storage and generation connections. It must
/// also close render afterwards, which does nothing if the desktop moved it on.
///
/// Call at most once per boot. It claims the code minting authority, which the
/// kernel's own boot path claims only on a physical machine.
let run (_gate: Ring3Gate) (window: Wire.Channel<unit>) (storage: Wire.Channel<unit> option)
        (generation: Wire.Transport option) (render: Wire.Channel<unit> option) : bool =
    let catalog = Option.bind (BlockProvider.mount BlockProvider.role) storage
    if storage.IsSome && catalog.IsNone then fail "storage did not mount"
    else
        match rboMintAuthority () with
        | None -> fail "minting authority already claimed"
        | Some minter -> runWindow minter window catalog generation render
