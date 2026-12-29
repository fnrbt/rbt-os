module Actor

// No display, GPU, IPC or process globals. The host binds the other end of
// this protocol to a scanout or to one ordinary surface of another instance.
let create () = CompositDispatch.create CompositWire.capacity
