module VideoCodec

open Wire

// Zero-copy VideoCodec/1 capability & event contract matching rbt-platform's
// IVideoCodecCap. Compressed bitstreams and NV12/P010/BGRA8 surfaces travel
// exclusively as off-heap SharedBuffer attachments (never copied onto the GC
// heap); wire records carry only scalar descriptors and opaque GPU tokens.

type OpenConfig =
    { CodecId: int
      ModeId: int
      PixelFmtId: int
      Width: int
      Height: int
      FpsNum: int
      FpsDen: int
      BitrateKbps: int
      MaxSurfaces: int }

type BitstreamSubmit =
    { SessionId: int
      Offset: int
      Length: int
      PtsNs: int64
      Flags: int
      SurfaceSlot: int
      Bitstream: SharedBuffer }

type EncodeSubmit =
    { SessionId: int
      SurfaceSlot: int
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      UvStride: int
      PtsNs: int64
      Flags: int
      Frame: SharedBuffer }

type DecodedFrameDesc =
    { SessionId: int
      LeaseId: int
      Generation: int
      Width: int
      Height: int
      YStride: int
      UvOffset: int
      UvStride: int
      PixelFmtId: int
      PtsNs: int64
      GpuSurfaceToken: int64
      Frame: SharedBuffer }

type EncodedPacketDesc =
    { SessionId: int
      Seq: int
      Offset: int
      Length: int
      PtsNs: int64
      Flags: int
      Bitstream: SharedBuffer }

[<Capability>]
type IVideoCodecCap =
    [<WireId(1); RequestReply>]
    abstract member Open : config: OpenConfig -> int
    [<WireId(2)>]
    abstract member SubmitDecode : packet: BitstreamSubmit -> unit
    [<WireId(3)>]
    abstract member SubmitEncode : frame: EncodeSubmit -> unit
    [<WireId(4)>]
    abstract member ReleaseLease : sessionId: int * leaseId: int * generation: int -> unit
    [<WireId(5); RequestReply>]
    abstract member Flush : sessionId: int -> int
    [<WireId(6); RequestReply>]
    abstract member Close : sessionId: int -> int

[<Protocol>]
type VideoCodecEvent =
    | [<WireId(1)>] FrameDecoded of desc: DecodedFrameDesc
    | [<WireId(2)>] PacketEncoded of desc: EncodedPacketDesc
    | [<WireId(3)>] Error of sessionId: int * status: int
    | [<WireId(4)>] Flushed of sessionId: int
    | [<WireId(5)>] Closed of sessionId: int * framesProcessed: int
