module MachineProtocol

// Machine manager contract, wire codec, actor-side client and host-side pump.
//
// Provider, Instance, Entry, Action and Pin hold callbacks and stay in the
// parent. Only Source, Machine, App and Offer cross the wire, and they name
// things by lane-local handle, never by provider id, machine id or grant token.
//
// The client has no endpoints. Its trusted host drives it with actor words.
// The host fetches each request once and returns one response for it.

[<Literal>]
let Text = 1
[<Literal>]
let Number = 2
[<Literal>]
let Toggle = 3 // Value is "0" or "1"
[<Literal>]
let Choice = 4 // Value is exactly one of Choices

type Field =
    { Key: string
      Label: string
      Kind: int
      Value: string
      Choices: string[]
      Min: int
      Max: int }

type Action =
    { Label: string
      Detail: string
      Section: string
      Destructive: bool
      Fields: Field[]
      /// Field values in order, already validated by the core. Returns status text.
      Invoke: string[] -> Result<string, string> }

type Entry =
    { Id: string // stable within a generation
      Label: string
      Detail: string
      Pinnable: bool
      /// Starts this exact machine if needed.
      Open: unit -> Result<string, string> }

type Instance =
    { Id: string // opaque, unique within the provider
      Generation: int64 // positive; changes on replacement or grant change, not start/stop
      Label: string
      Mode: string
      State: string
      Mark: string
      Detail: string
      Actions: Action[]
      Entries: Entry[] }

type Provider =
    { Label: string // display only; never dispatch on it
      Actions: unit -> Action[]
      Instances: unit -> Instance[] }

type Pin =
    { Provider: int64 // stable grant identity, not authority
      Machine: string
      Generation: int64
      Entry: string
      Label: string
      /// Revalidates membership, generation and entry on every call.
      Open: unit -> Result<string, string> }

type Pins =
    { Contains: Pin -> bool
      Add: Pin -> Result<string, string>
      Remove: Pin -> Result<string, string> }

// Source and machine handles are stable within a lane. A new snapshot
// invalidates every earlier offer and app handle.

type Offer =
    { Handle: int64
      Label: string
      Detail: string
      Section: string
      Destructive: bool
      Fields: Field[] }

type App =
    { Handle: int64
      Label: string
      Detail: string
      Pinnable: bool
      Pinned: bool }

type Machine =
    { Handle: int64
      Generation: int64
      Label: string
      Mode: string
      State: string
      Mark: string
      Detail: string
      Actions: Offer[]
      Entries: App[] }

type Source =
    { Handle: int64
      Label: string
      Actions: Offer[]
      Machines: Machine[] }

type Request =
    | Snapshot
    | Invoke of int64 * string[]
    | OpenApp of int64
    | PinApp of int64
    | UnpinApp of int64

type Reply =
    | Catalog of Result<Source[], string>
    | Status of Result<string, string>

[<Literal>]
let MaxFrameChars = 524288
[<Literal>]
let MaxRequestChars = 16384

// Tags occupy the high byte of a word. Three UTF-16 units are packed into the
// low 48 bits, first unit lowest; units past the end of the text are zero.

/// Returns the length of the waiting request, or 0. Stays 0 once the end of the
/// request has been read, so one request is never fetched as two.
[<Literal>]
let PollTag = 180
/// Low 32 bits: offset. Returns three units of the request.
[<Literal>]
let ReadTag = 181
/// Low 32 bits: response length. 0 means the request failed.
[<Literal>]
let BeginTag = 182
/// Low 48 bits: the next three units of the response.
[<Literal>]
let WriteTag = 183
/// Completes the response.
[<Literal>]
let EndTag = 184

// Integer: canonical decimal, then ';'. Bool: integer 0 or 1.
// String: length as an integer, then that many raw UTF-16 units.
// Array: count as an integer, then the items.

type private Writer =
    { Out: ResizeArray<char>
      Digits: char[] // scratch for putInt64; 20 holds any int64
      Limit: int
      mutable Fits: bool }

let private newWriter (limit: int) : Writer =
    { Out = ResizeArray<char>()
      Digits = Array.zeroCreate<char> 20
      Limit = limit
      Fits = true }

/// Reserve room for `count` more units, or fail the whole frame.
let private room (w: Writer) (count: int) : bool =
    if w.Fits && count > w.Limit - w.Out.Count then w.Fits <- false
    w.Fits

let private putInt64 (w: Writer) (value: int64) : unit =
    // Work with negative values: the most negative int64 has no positive twin.
    let mutable at: int = 20
    let mutable left: int64 = if value > 0L then 0L - value else value
    while at = 20 || left <> 0L do
        at <- at - 1
        w.Digits.[at] <- char (48 - int (left % 10L))
        left <- left / 10L
    let sign: int = if value < 0L then 1 else 0
    if room w (sign + 20 - at + 1) then
        if sign = 1 then w.Out.Add('-')
        while at < 20 do
            w.Out.Add(w.Digits.[at])
            at <- at + 1
        w.Out.Add(';')

let private putInt (w: Writer) (value: int) : unit = putInt64 w (int64 value)

let private putBool (w: Writer) (value: bool) : unit = putInt64 w (if value then 1L else 0L)

let private putString (w: Writer) (text: string) : unit =
    putInt w text.Length
    if room w text.Length then
        for i = 0 to text.Length - 1 do
            w.Out.Add(text.[i])

let private putArray (w: Writer) (put: Writer -> 'T -> unit) (items: 'T[]) : unit =
    putInt w items.Length
    let mutable i: int = 0
    while w.Fits && i < items.Length do
        put w items.[i]
        i <- i + 1

let private putField (w: Writer) (field: Field) : unit =
    putString w field.Key
    putString w field.Label
    putInt w field.Kind
    putString w field.Value
    putArray w putString field.Choices
    putInt w field.Min
    putInt w field.Max

let private putOffer (w: Writer) (offer: Offer) : unit =
    putInt64 w offer.Handle
    putString w offer.Label
    putString w offer.Detail
    putString w offer.Section
    putBool w offer.Destructive
    putArray w putField offer.Fields

let private putApp (w: Writer) (app: App) : unit =
    putInt64 w app.Handle
    putString w app.Label
    putString w app.Detail
    putBool w app.Pinnable
    putBool w app.Pinned

let private putMachine (w: Writer) (machine: Machine) : unit =
    putInt64 w machine.Handle
    putInt64 w machine.Generation
    putString w machine.Label
    putString w machine.Mode
    putString w machine.State
    putString w machine.Mark
    putString w machine.Detail
    putArray w putOffer machine.Actions
    putArray w putApp machine.Entries

let private putSource (w: Writer) (source: Source) : unit =
    putInt64 w source.Handle
    putString w source.Label
    putArray w putOffer source.Actions
    putArray w putMachine source.Machines

let private written (w: Writer) : string =
    if w.Fits then System.String(w.Out.ToArray()) else ""

// After the first error every read returns a default without advancing.

type private Reader =
    { Source: string
      mutable At: int
      mutable Valid: bool }

let private newReader (text: string) (limit: int) : Reader =
    { Source = text; At = 0; Valid = text.Length > 0 && text.Length <= limit }

let private getInt64 (r: Reader) : int64 =
    let text: string = r.Source
    let mutable negative: bool = false
    if r.Valid && r.At < text.Length && text.[r.At] = '-' then
        negative <- true
        r.At <- r.At + 1
    let first: int = r.At
    let mutable value: int64 = 0L // accumulated as a negative number
    let mutable go: bool = r.Valid
    while go do
        if r.At >= text.Length then
            r.Valid <- false
            go <- false
        else
            let digit: int = int text.[r.At] - 48
            if digit >= 0 && digit <= 9 then
                if value < -922337203685477580L || (value = -922337203685477580L && digit > 8) then
                    r.Valid <- false
                    go <- false
                else
                    value <- value * 10L - int64 digit
                    r.At <- r.At + 1
                    // Canonical form: no leading zeros and no "-0".
                    if value = 0L && (negative || r.At - first > 1) then
                        r.Valid <- false
                        go <- false
                    elif r.At - first > 1 && text.[first] = '0' then
                        r.Valid <- false
                        go <- false
            else
                if text.[r.At] <> ';' || r.At = first then r.Valid <- false
                else r.At <- r.At + 1
                go <- false
    if r.Valid && not negative && value < -9223372036854775807L then r.Valid <- false
    if not r.Valid then 0L
    elif negative then value
    else 0L - value

let private getInt (r: Reader) : int =
    let value: int64 = getInt64 r
    if value < -2147483648L || value > 2147483647L then
        r.Valid <- false
        0
    else int value

let private getBool (r: Reader) : bool =
    let value: int64 = getInt64 r
    if value <> 0L && value <> 1L then r.Valid <- false
    r.Valid && value = 1L

let private getString (r: Reader) : string =
    let length: int = getInt r
    // The length is checked against the text in hand before anything is allocated.
    if not r.Valid || length < 0 || length > r.Source.Length - r.At then
        r.Valid <- false
        ""
    elif length = 0 then ""
    else
        let text: string = r.Source.Substring(r.At, length)
        r.At <- r.At + length
        text

let private getArray (r: Reader) (get: Reader -> 'T) : 'T[] =
    let items: ResizeArray<'T> = ResizeArray<'T>()
    let count: int = getInt r
    // Every item takes at least two units, so a larger count cannot be honest.
    if count < 0 || count > (r.Source.Length - r.At) / 2 then r.Valid <- false
    let mutable i: int = 0
    while r.Valid && i < count do
        let item: 'T = get r
        if r.Valid then items.Add(item)
        i <- i + 1
    items.ToArray()

let private getField (r: Reader) : Field =
    let key: string = getString r
    let label: string = getString r
    let kind: int = getInt r
    let value: string = getString r
    let choices: string[] = getArray r getString
    let low: int = getInt r
    let high: int = getInt r
    { Key = key
      Label = label
      Kind = kind
      Value = value
      Choices = choices
      Min = low
      Max = high }

let private getOffer (r: Reader) : Offer =
    let handle: int64 = getInt64 r
    let label: string = getString r
    let detail: string = getString r
    let section: string = getString r
    let destructive: bool = getBool r
    let fields: Field[] = getArray r getField
    { Handle = handle
      Label = label
      Detail = detail
      Section = section
      Destructive = destructive
      Fields = fields }

let private getApp (r: Reader) : App =
    let handle: int64 = getInt64 r
    let label: string = getString r
    let detail: string = getString r
    let pinnable: bool = getBool r
    let pinned: bool = getBool r
    { Handle = handle
      Label = label
      Detail = detail
      Pinnable = pinnable
      Pinned = pinned }

let private getMachine (r: Reader) : Machine =
    let handle: int64 = getInt64 r
    let generation: int64 = getInt64 r
    let label: string = getString r
    let mode: string = getString r
    let state: string = getString r
    let mark: string = getString r
    let detail: string = getString r
    let actions: Offer[] = getArray r getOffer
    let entries: App[] = getArray r getApp
    { Handle = handle
      Generation = generation
      Label = label
      Mode = mode
      State = state
      Mark = mark
      Detail = detail
      Actions = actions
      Entries = entries }

let private getSource (r: Reader) : Source =
    let handle: int64 = getInt64 r
    let label: string = getString r
    let actions: Offer[] = getArray r getOffer
    let machines: Machine[] = getArray r getMachine
    { Handle = handle
      Label = label
      Actions = actions
      Machines = machines }

/// The frame parsed cleanly and nothing follows it.
let private finished (r: Reader) : bool = r.Valid && r.At = r.Source.Length

[<Literal>]
let private SnapshotFrame = 1
[<Literal>]
let private InvokeFrame = 2
[<Literal>]
let private OpenFrame = 3
[<Literal>]
let private PinFrame = 4
[<Literal>]
let private UnpinFrame = 5

[<Literal>]
let private CatalogFrame = 1
[<Literal>]
let private CatalogErrorFrame = 2
[<Literal>]
let private StatusFrame = 3
[<Literal>]
let private StatusErrorFrame = 4

let private putHandleFrame (w: Writer) (kind: int) (handle: int64) : unit =
    putInt w kind
    putInt64 w handle

let private putTextFrame (w: Writer) (kind: int) (text: string) : unit =
    putInt w kind
    putString w text

/// Returns "" if the request exceeds MaxRequestChars. "" never decodes.
let encodeRequest (request: Request) : string =
    let w: Writer = newWriter MaxRequestChars
    match request with
    | Snapshot -> putInt w SnapshotFrame
    | Invoke (handle, values) ->
        putHandleFrame w InvokeFrame handle
        putArray w putString values
    | OpenApp handle -> putHandleFrame w OpenFrame handle
    | PinApp handle -> putHandleFrame w PinFrame handle
    | UnpinApp handle -> putHandleFrame w UnpinFrame handle
    written w

let decodeRequest (s: string) : Request option =
    let r: Reader = newReader s MaxRequestChars
    let kind: int = getInt r
    if not r.Valid || kind < SnapshotFrame || kind > UnpinFrame then None
    elif kind = SnapshotFrame then
        if finished r then Some Snapshot else None
    else
        let handle: int64 = getInt64 r
        if kind = InvokeFrame then
            let values: string[] = getArray r getString
            if finished r then Some (Invoke (handle, values)) else None
        elif not (finished r) then None
        elif kind = OpenFrame then Some (OpenApp handle)
        elif kind = PinFrame then Some (PinApp handle)
        else Some (UnpinApp handle)

/// Returns "" if the reply exceeds MaxFrameChars. Sent as a zero-length
/// response, that reaches the client as an error.
let encodeReply (reply: Reply) : string =
    let w: Writer = newWriter MaxFrameChars
    match reply with
    | Catalog (Ok sources) ->
        putInt w CatalogFrame
        putArray w putSource sources
    | Catalog (Error message) -> putTextFrame w CatalogErrorFrame message
    | Status (Ok message) -> putTextFrame w StatusFrame message
    | Status (Error message) -> putTextFrame w StatusErrorFrame message
    written w

let decodeReply (s: string) : Reply option =
    let r: Reader = newReader s MaxFrameChars
    let kind: int = getInt r
    if not r.Valid || kind < CatalogFrame || kind > StatusErrorFrame then None
    elif kind = CatalogFrame then
        let sources: Source[] = getArray r getSource
        if finished r then Some (Catalog (Ok sources)) else None
    else
        let message: string = getString r
        if not (finished r) then None
        elif kind = CatalogErrorFrame then Some (Catalog (Error message))
        elif kind = StatusFrame then Some (Status (Ok message))
        else Some (Status (Error message))

[<Literal>]
let private Idle = 0
[<Literal>]
let private Queued = 1    // waiting for the host to read it
[<Literal>]
let private Sent = 2      // read to the end; the host may be acting on it
[<Literal>]
let private Receiving = 3 // response begun

type Client =
    private
        { mutable Phase: int
          mutable Outgoing: string
          mutable WantsCatalog: bool
          mutable Expected: int
          mutable Incoming: ResizeArray<char>
          mutable Answer: Reply option }

let createClient () : Client =
    { Phase = Idle
      Outgoing = ""
      WantsCatalog = false
      Expected = 0
      Incoming = ResizeArray<char>()
      Answer = None }

/// True from queueing a request until its reply is taken. Requests made while
/// busy are ignored, so check this first.
let busy (client: Client) : bool = client.Phase <> Idle || Option.isSome client.Answer

let private failure (wantsCatalog: bool) (message: string) : Reply =
    if wantsCatalog then Catalog (Error message) else Status (Error message)

let private queue (client: Client) (request: Request) (wantsCatalog: bool) : unit =
    if not (busy client) then
        let text: string = encodeRequest request
        if text.Length = 0 then
            client.Answer <- Some (failure wantsCatalog "The request is too large. Nothing was sent.")
        else
            client.Outgoing <- text
            client.WantsCatalog <- wantsCatalog
            client.Phase <- Queued

// Each call queues one request; its answer arrives through takeReply. Call
// snapshot after every action's reply, including failures: the action may have
// changed something and earlier offer and app handles may no longer be valid.

let snapshot (client: Client) : unit = queue client Snapshot true

let invoke (client: Client) (handle: int64) (values: string[]) : unit =
    queue client (Invoke (handle, values)) false

let openApp (client: Client) (handle: int64) : unit = queue client (OpenApp handle) false

let pin (client: Client) (handle: int64) : unit = queue client (PinApp handle) false

let unpin (client: Client) (handle: int64) : unit = queue client (UnpinApp handle) false

/// Take the finished reply, at most once.
let takeReply (client: Client) : Reply option =
    let answer: Reply option = client.Answer
    client.Answer <- None
    answer

let private unitAt (text: string) (at: int) : int64 =
    if at < text.Length then int64 (int text.[at]) else 0L

let private readChunk (client: Client) (offset: int64) : int64 =
    let text: string = client.Outgoing
    if (client.Phase <> Queued && client.Phase <> Sent) || offset >= int64 text.Length then 0L
    else
        let at: int = int offset
        if at + 3 >= text.Length then client.Phase <- Sent
        unitAt text at ||| (unitAt text (at + 1) <<< 16) ||| (unitAt text (at + 2) <<< 32)

let private beginResponse (client: Client) (length: int64) : unit =
    // The host may fail a request it has not read. Only a request it has read
    // can have a real response.
    if client.Phase = Sent || client.Phase = Receiving || (client.Phase = Queued && length = 0L) then
        client.Expected <- (if length > int64 MaxFrameChars then 0 else int length)
        client.Incoming <- ResizeArray<char>()
        client.Phase <- Receiving

let private writeChunk (client: Client) (word: int64) : unit =
    if client.Phase = Receiving then
        let mutable i: int = 0
        while i < 3 && client.Incoming.Count < client.Expected do
            client.Incoming.Add(char (int ((word >>> (16 * i)) &&& 0xFFFFL)))
            i <- i + 1

let private endResponse (client: Client) : unit =
    if client.Phase = Receiving then
        let decoded: Reply option =
            if client.Expected = 0 || client.Incoming.Count <> client.Expected then None
            else decodeReply (System.String(client.Incoming.ToArray()))
        let lost: Reply =
            if client.WantsCatalog then failure true "The machine list is unavailable."
            else failure false "No valid response. The action may still have taken effect."
        let answer: Reply =
            match decoded with
            | Some (Catalog result) -> if client.WantsCatalog then Catalog result else lost
            | Some (Status result) -> if client.WantsCatalog then lost else Status result
            | None -> lost
        client.Answer <- Some answer
        client.Outgoing <- ""
        client.Expected <- 0
        client.Incoming <- ResizeArray<char>()
        client.Phase <- Idle

/// Handle one word from the host. Unknown or out-of-order words do nothing and
/// return 0.
let step (client: Client) (word: int64) : int64 =
    let tag: int = int (uint64 word >>> 56)
    let low: int64 = word &&& 0xFFFFFFFFL
    if tag = PollTag then
        if client.Phase = Queued then int64 client.Outgoing.Length else 0L
    elif tag = ReadTag then readChunk client low
    elif tag = BeginTag then
        beginResponse client low
        0L
    elif tag = WriteTag then
        writeChunk client word
        0L
    elif tag = EndTag then
        endResponse client
        0L
    else 0L

// WindowWire results after which the actor must not be driven further.
[<Literal>]
let private ActorFault = -1L
[<Literal>]
let private ActorStop = 2L

// Requests served by one pump: an action, its refresh, and some slack.
[<Literal>]
let private MaxChain = 4

let private word (tag: int) (low: int64) : int64 = (int64 tag <<< 56) ||| low

/// Copy the actor's request out. "" if any returned word is malformed.
let private readRequest (send: int64 -> int64) (length: int) : string =
    let chars: char[] = Array.zeroCreate<char> length
    let mutable at: int = 0
    let mutable ok: bool = true
    while ok && at < length do
        let units: int64 = send (word ReadTag (int64 at))
        // Only 48 bits are meaningful. A fault has all of them set.
        if (units >>> 48) <> 0L then ok <- false
        else
            let mutable i: int = 0
            while i < 3 && at + i < length do
                chars.[at + i] <- char (int ((units >>> (16 * i)) &&& 0xFFFFL))
                i <- i + 1
            at <- at + 3
    if ok then System.String(chars) else ""

/// Copy a response in. False if the actor faulted.
let private writeResponse (send: int64 -> int64) (text: string) : bool =
    let length: int = text.Length
    let mutable ok: bool = send (word BeginTag (int64 length)) <> ActorFault
    let mutable at: int = 0
    while ok && at < length do
        let mutable units: int64 = 0L
        let mutable i: int = 0
        while i < 3 && at + i < length do
            units <- units ||| (int64 (int text.[at + i]) <<< (16 * i))
            i <- i + 1
        ok <- send (word WriteTag units) <> ActorFault
        at <- at + 3
    ok && send (word EndTag 0L) <> ActorFault

/// Carry the actor's waiting requests through `exchange` and return its new
/// window status, or `status` unchanged if it had none. The actor always gets a
/// response, empty on failure. Requests beyond MaxChain wait for the next pump.
let pump (exchange: string -> string) (send: int64 -> int64) (status: int64) : int64 =
    let mutable current: int64 = status
    let mutable left: int = MaxChain
    while left > 0 && current <> ActorFault && current <> ActorStop do
        left <- left - 1
        let length: int64 = send (word PollTag 0L)
        if length = 0L then left <- 0
        elif length < 0L then current <- ActorFault
        else
            let text: string =
                if length > int64 MaxRequestChars then ""
                else readRequest send (int length)
            let reply: string = if text.Length = 0 then "" else exchange text
            if writeResponse send reply then current <- send (39L <<< 56)
            else current <- ActorFault
    current
