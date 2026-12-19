module AppProbe

[<Measure>] type private columns
[<Measure>] type private rows

type private Topic = Audio | Video | Notes
type private Query = Next of Topic | Last of Topic

type private Paragraph = { Topic: Topic; Words: int<columns> list }
type private Catalog =
    { Paragraphs: Paragraph[]
      RowOffsets: int<rows>[]
      TopicIndex: int[][]
      NextMatch: int[]
      Width: int<columns> }

let private check ok reason = if not ok then failwith reason

let private topicSlot topic =
    match topic with
    | Audio -> 0
    | Video -> 1
    | Notes -> 2

// The fixture is ASCII, with one topic and space-separated words per line.
// Use the same UTF-8 reader as the OS, once per source line rather than once
// per paragraph. All parsed nodes and indexes are allocated by their worker.
let private encodeLine (text: string) =
#if RBT
    let count = int (strByteLen text)
    Array.init count (fun i -> byte (strByteAt text i))
#else
    System.Text.Encoding.UTF8.GetBytes text
#endif

let rec private readWords (line: byte[]) start =
    let mutable stop = start
    while stop < line.Length && line.[stop] <> 32uy do stop <- stop + 1
    check (stop > start) "app probe empty word"
    let width = (stop - start) * 1<columns>
    if stop = line.Length then [width]
    else width :: readWords line (stop + 1)

let private parseParagraph (line: byte[]) =
    check (line.Length > 2 && line.[1] = 58uy) "app probe paragraph syntax"
    let topic =
        match line.[0] with
        | 65uy -> Audio
        | 86uy -> Video
        | 78uy -> Notes
        | _ -> failwith "app probe paragraph topic"
    { Topic = topic; Words = readWords line 2 }

let rec private wrap width used count words =
    match words with
    | [] -> count
    | word :: rest ->
        let next = if used = 0<columns> then word else used + 1<columns> + word
        if next <= width then wrap width next count rest
        else wrap width word (count + 1<rows>) rest

let private layOut width paragraph = wrap width 0<columns> 1<rows> paragraph.Words

let private buildCatalog width =
    let source =
        [| "A:mix stereo tracks before export"
           "V:crop and scale frames for preview"
           "A:normalize loud clips and remove background noise"
           "N:open searchable project notes and export them" |]
        |> Array.map encodeLine
    let count = 2048 * source.Length
    let paragraphs = Array.zeroCreate<Paragraph> count
    let offsets = Array.zeroCreate<int<rows>> (count + 1)
    let counts = Array.zeroCreate<int> 3
    for i = 0 to count - 1 do
        let paragraph = parseParagraph source.[i % source.Length]
        paragraphs.[i] <- paragraph
        offsets.[i + 1] <- offsets.[i] + layOut width paragraph
        let slot = topicSlot paragraph.Topic
        counts.[slot] <- counts.[slot] + 1
#if RBT
        if i % 128 = 127 then procCheckpoint () |> ignore
#endif
    let index = Array.map (fun n -> Array.zeroCreate<int> n) counts
    let nextMatch = Array.zeroCreate<int> counts.Length
    for i = 0 to count - 1 do
        let slot = topicSlot paragraphs.[i].Topic
        let dest = nextMatch.[slot]
        index.[slot].[dest] <- i
        nextMatch.[slot] <- dest + 1
    for slot = 0 to nextMatch.Length - 1 do
        nextMatch.[slot] <- 0
    { Paragraphs = paragraphs; RowOffsets = offsets; TopicIndex = index
      NextMatch = nextMatch; Width = width }

// Fingerprint every paragraph's topic, index and row origin; compare with
// the same source on the development host, not just a count of records.
let private layoutDigest (catalog: Catalog) =
    let mutable digest = 0
    for matches in catalog.TopicIndex do
        for i in matches do
            digest <- (digest * 31 + i + int catalog.RowOffsets.[i]) % 10000019
    digest

#if !RBT
let reference width = buildCatalog (width * 1<columns>) |> layoutDigest
#else
// The endpoints carry only fixed-size scalar records. In particular, the
// catalog, cursor array and closure environment never leave the worker heap.
type private Client = { Send: SendEndpoint; Receive: RecvEndpoint }
type private Server = { Request: RecvEndpoint; Reply: SendEndpoint }
type private View = { Frame: int<columns>; Margin: int<columns> }
type private AppPorts = { Commands: Server; Viewport: Client }
type private Session = { Id: ProcIdentity; ViewId: ProcIdentity; Call: Client }

let private link () =
    let struct (_, send, request) = endpointCreate 4
    let struct (_, reply, receive) = endpointCreate 16
    check (send <> 0L<sendendpoint> && reply <> 0L<sendendpoint>) "app probe endpoint allocation"
    struct ({ Send = send; Receive = receive }, { Request = request; Reply = reply })

let private moveSend tx id =
    let moved = endpointMoveSend tx id false
    check (moved <> 0L<sendendpoint>) "app probe wire sender"
    moved

let private moveRecv rx id =
    let moved = endpointMoveRecv rx id false
    check (moved <> 0L<recvendpoint>) "app probe wire receiver"
    moved

let private moveServer port id = { Request = moveRecv port.Request id; Reply = moveSend port.Reply id }
let private moveClient port id = { Send = moveSend port.Send id; Receive = moveRecv port.Receive id }

let private send tx value = check (endpointTrySend tx value = 1) "app probe send"
let private receive rx = syncUntil (endpointRecvEvent rx) (deadlineInMs 15000L<ms>)

let private sendFrame tx kind a b c =
    check (endpointTrySend4 tx kind a b c = 1) "app probe send frame"

let private readFrame rx expected =
    check (receive rx = expected) "app probe missing or unexpected frame"
    let struct (status, a, b, c) = endpointTryRead3 rx
    check (status = 1) "app probe truncated frame"
    struct (a, b, c)

let private serveViewport (port, view) =
    check (receive port.Request = 1) "app probe viewport request"
    send port.Reply (int (view.Frame - 2 * view.Margin))

let private contentWidth port =
    send port.Send 1
    let width = receive port.Receive * 1<columns>
    check (width >= 16<columns>) "app probe viewport width"
    endpointCloseRecv port.Receive |> ignore
    width

let private collect () =
    let before = gcCollections ()
    gcCollect ()
    let live = gcLiveBytes ()
    check (gcCollections () > before && live >= 524288L<bytes>) "app probe forced collection or retained catalog"
    live

let private advance (catalog: Catalog) slot = catalog.NextMatch.[slot] <- catalog.NextMatch.[slot] + 1

let private application (ports: AppPorts, sample: CodePtr) =
    // Observe the continuation of this very call, not a closure adapter.
    // Only the image-relative coordinate leaves this trusted worker.
    let pc = callCode0 sample
    let offset = pc - int64 (bootImageBase ())
    putS "[APP-PROBE] continuation "
    putxL offset
    nl ()
    check (offset > 0L && offset < int64 (bootImageBytes ())) "app code outside native image"
    send ports.Commands.Reply (int offset)
    let width = contentWidth ports.Viewport
    let slot = rootAlloc<Catalog> ()
    rootSet slot (buildCatalog width)
    let live = collect ()
    let initial = rootGet slot
    let count = initial.Paragraphs.Length
    check (count = 8192 && initial.TopicIndex.[topicSlot Audio].Length = 4096) "app probe catalog size"
    sendFrame ports.Commands.Reply 2 (int width) (int initial.RowOffsets.[count]) (int live)
    send ports.Commands.Reply (layoutDigest initial)

    let commands = endpointRecvEvent ports.Commands.Request
    let mutable request = sync commands 0
    while request <> ENDPOINT_CLOSED do
        check (request >= 0 && request < 6) "app probe query"
        let topic = request % 3
        let next = request < 3
        if next then advance (rootGet slot) topic
        collect () |> ignore
        let kept = rootGet slot
        let matches = kept.TopicIndex.[topic]
        let ordinal = if next then kept.NextMatch.[topic] - 1 else matches.Length - 1
        let paragraphId = matches.[ordinal]
        let first = kept.RowOffsets.[paragraphId]
        let span = kept.RowOffsets.[paragraphId + 1] - first
        let paragraph = kept.Paragraphs.[paragraphId]
        check (topicSlot paragraph.Topic = topic && layOut kept.Width paragraph = span) "app probe retained index or layout"
        sendFrame ports.Commands.Reply 3 ordinal (int first) (int span)
        request <- sync commands 0
    rootFree slot
    endpointCloseSend ports.Commands.Reply |> ignore

let private start sample view =
    let struct (viewport, provider) = link ()
    let viewId =
        spawnWithEndpointWiring "app-viewport" 0 (heapSize 262144L<bytes>) 65536L<bytes>
            (fun id -> Some (moveServer provider id, view)) serveViewport
    check (viewId <> 0L<procidentity>) "app probe viewport spawn"
    let struct (client, server) = link ()
    let id =
        spawnWithEndpointWiring "app-catalog" 0 (heapSize 8388608L<bytes>) 65536L<bytes>
            (fun id -> Some ({ Commands = moveServer server id; Viewport = moveClient viewport id }, sample)) application
    check (id <> 0L<procidentity>) "app probe worker spawn"
    { Id = id; ViewId = viewId; Call = client }

let private retired id =
    let deadline = deadlineInMs 2000L<ms>
    while not (rtProcRetired id) && not (deadlinePassed deadline) do yield_ ()
    check (rtProcRetired id) "app probe retirement"

let private ready session (width: int<columns>) (height: int<rows>) =
    let code = receive session.Call.Receive
    let struct (actualWidth, actualHeight, live) = readFrame session.Call.Receive 2
    check (code >= 0 && actualWidth = int width && actualHeight = int height) "app probe viewport or document layout"
    let digest = receive session.Call.Receive
    putS "[APP-PROBE] layout "
    putd actualWidth
    putc 32
    putd digest
    nl ()
    retired session.ViewId
    struct (code, live)

let private query session request ordinal (row: int<rows>) (span: int<rows>) =
    let command = match request with Next topic -> topicSlot topic | Last topic -> 3 + topicSlot topic
    send session.Call.Send command
    let struct (actualOrdinal, actualRow, actualSpan) = readFrame session.Call.Receive 3
    check (actualOrdinal = ordinal && actualRow = int row && actualSpan = int span) "app probe cursor or search result"

let private stop session =
    check (endpointCloseSend session.Call.Send) "app probe shutdown command"
    retired session.Id
    check (receive session.Call.Receive = ENDPOINT_CLOSED) "app probe shutdown response"

let private run () =
    let narrow = { Frame = 24<columns>; Margin = 2<columns> }
    let wide = { Frame = 36<columns>; Margin = 2<columns> }
    // Test instrumentation only: mov rax,[rsp]; ret. No arguments, heap
    // access or callbacks. The supervisor owns it through worker retirement.
    let sample = stubInstall "app-sample" [| 0x48uy; 0x8buy; 0x04uy; 0x24uy; 0xc3uy |] []
    let a = start sample narrow
    let b = start sample wide
    let struct (codeA, liveA) = ready a 20<columns> 20480<rows>
    let struct (codeB, liveB) = ready b 32<columns> 14336<rows>
    check (a.Id <> b.Id && not (rtProcRetired a.Id) && not (rtProcRetired b.Id) && codeA = codeB) "app probe live shared code"
    query a (Next Audio) 0 0<rows> 2<rows>
    query b (Next Audio) 0 0<rows> 1<rows>
    query a (Next Audio) 1 4<rows> 3<rows>
    stop a
    query b (Next Audio) 1 3<rows> 2<rows>
    let replacement = start sample narrow
    query b (Last Audio) 4095 14332<rows> 2<rows>
    query b (Next Audio) 2 7<rows> 1<rows>
    let struct (codeReplacement, liveReplacement) = ready replacement 20<columns> 20480<rows>
    check (a.Id <> replacement.Id && b.Id <> replacement.Id && rtProcRetired a.Id && codeA = codeReplacement &&
           endpointTrySend a.Call.Send (topicSlot Audio) = ENDPOINT_CLOSED) "app probe restart identity or stale channel"
    query replacement (Next Audio) 0 0<rows> 2<rows>
    stop replacement
    stop b
    stubFree sample
    putS "[APP-PROBE] shared-rva="
    putd codeA
    putS " live-bytes="
    putd liveA
    putc 47
    putd liveB
    putc 47
    putd liveReplacement
    nl ()
    putS "[APP-PROBE] PASS 8192 paragraphs; widths 20/32; cursors 2/3; restart reset; forced GC\n"

let boot () =
    let id = spawnProc "app-probe" 0 (heapSize 262144L<bytes>) 65536L<bytes> run
    check (id <> 0<pid>) "app probe supervisor spawn"
#endif
