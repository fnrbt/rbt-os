// The network manifest runs Kernel's production provider wiring and scheduler.
module NetworkBoot

let main () : int64 =
    Kernel.kernelSchedule ()
