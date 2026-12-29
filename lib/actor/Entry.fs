module ActorEntry

// Compiled last, so the actor sees only its protocol. Each invocation of
// <main> publishes a fresh state machine in the current heap's root 0.
type private CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("root_set")>]
let private publish (slot: int64) (step: int64 -> int64) : unit = ()

let main () =
    publish 0L (Actor.create ())
    0L
