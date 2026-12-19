/// Host build: what kernel boot does before any driver runs, on the simulated machine. Compiled after the
/// layer files (it calls them). Test groups start from `boot`.
module HostBoot

/// A fresh machine with nothing calibrated (time reads panic: COM1 text, then cli/hlt -> HostFault).
let resetUncalibrated () =
    lyrRtReset ()              // procs of the previous machine end first
    Raw.scratchReset ()
    HostLayer.HostMachine.reset ()
    Raw.sti ()                 // interrupts on, as after boot (a previous panic left them off)
    lyrTimeTscPerUs <- 0L
    lyrTimeTsc0 <- 0L

/// A fresh machine after kernel boot: the TSC rate handed to time.fs (the host TSC runs at 1000 ticks/us).
let boot () =
    resetUncalibrated ()
    timeSetTscPerUs 1000L

/// The idle loop: run ready procs until none is ready (deterministic round-robin; bounded).
let runProcs () = lyrRtRun 100000
