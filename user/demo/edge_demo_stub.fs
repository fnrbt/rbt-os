module EdgeDemo

// Minimal Core-profile stub for EdgeDemo (no DesktopHost / OsPanel linked in Core).

type EdgeDemoPlan =
    { RunScript: bool
      InputTx: SendEndpoint
      InputRx: RecvEndpoint }

let makeEdgePanelOverlay (_args: obj) : obj option = None

let prepare () : EdgeDemoPlan option = None

let boot (_plan: EdgeDemoPlan option) : unit = ()
