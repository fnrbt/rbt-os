module Actor

// Host service words carry tags outside WindowWire's range. The top tags set
// the sign bit, so mask after the arithmetic shift.
let private serviceTag (word: int64) = int (word >>> 56) &&& 255
let private firstService = 180
let private lastService = 184
// Sent by the host after a reply to collect the window's redraw status.
let private statusTag = 39

let create () : int64 -> int64 =
    let client = MachineProtocol.createClient ()
    let mutable deliver: (MachineProtocol.Reply -> unit) option = None
    let window =
        Window.run (fun caps ->
            let app, receive = MachinesView.start client
            deliver <- Some (fun reply ->
                receive reply
                caps.Window.Invalidate())
            app)
    fun word ->
        let tag = serviceTag word
        if tag >= firstService && tag <= lastService then
            let result = MachineProtocol.step client word
            match MachineProtocol.takeReply client with
            | Some reply ->
                match deliver with
                | Some handler -> handler reply
                | None -> ()
            | None -> ()
            result
        elif tag = statusTag then
            // A zero scroll changes nothing, but returns the real status.
            window (WindowWire.axis 0 0)
        else window word
