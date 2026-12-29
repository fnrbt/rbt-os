module Graphics

open Wire

// Slot numbers are meaningful only on their delivering connection. The image
// reference is attached by the kernel, never selected by an integer field.
type OpenWindow = { W: int; H: int; Flags: int; X: int; Y: int; Placement: int }
type Frame =
    { Sid: int; Serial: int; Stride: int; Dx: int; Dy: int; Dw: int; Dh: int; Image: SharedBuffer }

// A recursive presenter can publish several disjoint repairs in one record.
// Each box packs two unsigned 16-bit corners. Zero terminates the list.
type Regions =
    { Sid: int; Serial: int; A: int64; B: int64; C: int64; D: int64; E: int64; Image: SharedBuffer }

type Title = { Length: int; A: int64; B: int64; C: int64; D: int64; E: int64 }

// Only the provider on a candidate-enabled connection may overlay the
// focused target. Both its current configuration and focus lease must match.
type CandidateFrame =
    { Sid: int; Serial: int; Lease: int64; Caret: int64; Width: int; Height: int; Image: SharedBuffer }

[<Protocol>]
type Request =
    | [<WireId(1)>] Open of spec: OpenWindow
    | [<WireId(2)>] Create of spec: OpenWindow
    | [<WireId(3)>] Present of frame: Frame
    | [<WireId(4)>] Destroy of sid: int
    | [<WireId(5)>] PresentRegions of regions: Regions
    | [<WireId(6)>] Brightness of percent: int
    | [<WireId(7)>] Move of sid: int * x: int * y: int
    | [<WireId(8)>] Resize of sid: int * width: int * height: int
    | [<WireId(9)>] SetTitle of sid: int * title: Title
    | [<WireId(10)>] Candidate of frame: CandidateFrame
    | [<WireId(11)>] DismissCandidate of sid: int
    // Raw relative capture: operation 0 releases, 1 acquires, 2 polls.
    | [<WireId(12)>] RelativePointer of sid: int * serial: int * operation: int
    // Private to recursive compositors. Both carry the full desktop base and its
    // damage. Behind the base, a replacement has the child's source and clips, a
    // placement only new clips for the child already committed.
    | [<WireId(13)>] ReplaceRegions of regions: Regions
    | [<WireId(14)>] PlaceRegions of regions: Regions
