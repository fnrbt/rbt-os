module Clipboard

open Wire

// Zero-copy capability-gated clipboard promoting `lib/protocols/Paste.fs`'s
// chooser philosophy to ProtocolGen + off-heap SharedBuffer attachments.
//
// Pipeline boundary:
//   - `ClientRequest` / `ClientResponse` (`ClipboardClient`): held by ordinary
//     apps. Never exposes history or other apps' offers; `RequestPaste` delivers
//     at most ONE chosen entry after trusted Powerbox chooser approval or a
//     compositor-verified `Ctrl+V` gesture.
//   - `ChooserRequest` / `ChooserResponse` (`ClipboardChooser`): held ONLY by
//     the trusted Powerbox picker and Settings. The server strictly omits/masks
//     `preview` whenever `Sensitivity.Secret` is set.

[<RequireQualifiedAccess>]
type Sensitivity =
    | Normal
    | Secret

[<RequireQualifiedAccess>]
type MimeKind =
    | TextUtf8
    | ImagePng
    | UriList
    | Binary

[<RequireQualifiedAccess>]
type ClipboardError =
    | Ok
    | Empty
    | Expired
    | Denied
    | TooLarge

type HistoryMeta =
    { EntryId: int64
      Mime: MimeKind
      Sensitivity: Sensitivity
      ByteLen: int
      AgeSec: int
      ExpiresSec: int
      Pinned: bool }

// App-facing plane: blind offer and user-approved single-entry paste.
[<Protocol>]
type ClientRequest =
    | [<WireId(1)>] Offer of mime: MimeKind * sensitivity: Sensitivity * ttlSec: uint16 * byteLen: int * payload: SharedBuffer
    | [<WireId(2)>] RequestPaste

[<Protocol>]
type ClientResponse =
    | [<WireId(1)>] PasteDelivered of mime: MimeKind * byteLen: int * payload: SharedBuffer
    | [<WireId(2)>] PasteCancelled
    | [<WireId(3)>] Ack of status: ClipboardError

// Trusted Powerbox chooser & Settings plane ONLY.
[<Protocol>]
type ChooserRequest =
    | [<WireId(1)>] ListHistory
    | [<WireId(2)>] ApprovePaste of entryId: int64 * ticketId: int64
    | [<WireId(3)>] CancelPaste of ticketId: int64
    | [<WireId(4)>] Pin of entryId: int64 * pinned: bool
    | [<WireId(5)>] Delete of entryId: int64
    | [<WireId(6)>] ClearAll

[<Protocol>]
type ChooserResponse =
    | [<WireId(1)>] HistoryEntry of index: int * total: int * meta: HistoryMeta * preview: SharedBuffer
    | [<WireId(2)>] Ack of status: ClipboardError
