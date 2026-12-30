module VirglProbe

// A fixed VirGL workload for the boot preflight, and the pixels that it must give.
// Source: tests/virgl-input/combined.json
//   SHA-256 4909fe0bbc6f6665c4600e18519f3abd2eb3f887c9f5d29a2ad0264aa4686729
//
// 39 VGW1 requests of epoch 1 and context 1, where each generation equals its resource ID:
//   1 OPEN, 18 ATTACH, 17 WRITE, 1 SUBMIT, 1 READ of the target, 1 CLOSE
// Resource 1 is the 32x24 RGBA8 target, 2 to 17 are 1x1 textures and 18 holds the vertices.
// This only fills zeroed arrays of fixed size. It does not read or interpret any of it.

// ---- little-endian writers ---------------------------------------------------
// Offsets for words and fill are DWORDs, and for text bytes, all after the frame's header.

let private put (b: byte[]) (at: int) (value: uint32) : unit =
    b.[at] <- byte (value &&& 0xFFu)
    b.[at + 1] <- byte ((value >>> 8) &&& 0xFFu)
    b.[at + 2] <- byte ((value >>> 16) &&& 0xFFu)
    b.[at + 3] <- byte ((value >>> 24) &&& 0xFFu)

let private words (b: byte[]) (at: int) (values: uint32[]) : unit =
    for i = 0 to values.Length - 1 do put b (32 + 4 * (at + i)) values.[i]

let private fill (b: byte[]) (at: int) (count: int) (value: uint32) : unit =
    for i = 0 to count - 1 do put b (32 + 4 * (at + i)) value

// Returns the offset after the text.
let private text (b: byte[]) (at: int) (s: string) : int =
    for i = 0 to s.Length - 1 do b.[32 + at + i] <- byte (int s.[i])
    at + s.Length

// ---- requests ----------------------------------------------------------------

// A request with a zeroed payload.
let private frame (op: uint32) (sequence: int) (id: int) (payloadBytes: int) : byte[] =
    let b = Array.zeroCreate<byte> (32 + payloadBytes)
    put b 0 0x31574756u // "VGW1"
    put b 4 op
    put b 8 1u // epoch
    put b 12 (uint32 sequence)
    put b 16 1u // context
    put b 20 (uint32 id)
    put b 24 (uint32 id) // generation
    put b 28 (uint32 payloadBytes)
    b

// Target, format, bind, width, height, depth, array size, last level, samples, flags.
let private attach (id: int) : byte[] =
    let b = frame 2u (1 + id) id 40
    if id = 1 then words b 0 [| 2u; 67u; 2u; 32u; 24u; 1u; 1u; 0u; 0u; 0u |]
    elif id < 18 then words b 0 [| 2u; 67u; 10u; 1u; 1u; 1u; 1u; 0u; 0u; 0u |]
    else words b 0 [| 0u; 64u; 16u; 96u; 1u; 1u; 1u; 0u; 0u; 0u |]
    b

// x, y, width, height, then the contents.
let private write (id: int) : byte[] =
    let b = frame 3u (18 + id) id (if id = 18 then 112 else 20)
    if id = 18 then
        // Three vertices: position, then texture coordinates.
        words b 0 [| 0u; 0u; 96u; 1u |]
        words b 4 [| 0xBF800000u; 0xBF800000u; 0u; 0x3F800000u; 0u; 0u; 0u; 0x3F800000u |]
        words b 12 [| 0x40400000u; 0xBF800000u; 0u; 0x3F800000u; 0x40000000u; 0u; 0u; 0x3F800000u |]
        words b 20 [| 0xBF800000u; 0x40400000u; 0u; 0x3F800000u; 0u; 0x40000000u; 0u; 0x3F800000u |]
    else
        let texels = [| 0xFF011001u; 0x00010F02u; 0x00010E03u; 0x00010D04u
                        0x00010C05u; 0x00010B06u; 0x00010A07u; 0x00010908u
                        0x00010809u; 0x0001070Au; 0x0001060Bu; 0x0001050Cu
                        0x0001040Du; 0x0001030Eu; 0x0001020Fu; 0x00010110u |]
        words b 0 [| 0u; 0u; 1u; 1u; texels.[id - 2] |]
    b

// ---- command stream ----------------------------------------------------------
// One group of writes per packet, whose header is length <<< 16 ||| object <<< 8 ||| command.
// Runs of more than 8 zero DWORDs are left out.

let private vertexShader (b: byte[]) : unit =
    words b 4 [| 0x01330401u; 1u; 0u; 0x000004B6u; 147u; 0u |]
    let mutable p = 40 // byte offset in the stream
    p <- text b p "VERT\nDCL IN[0]\nDCL IN[1]\nDCL OUT[0], POSITION\nDCL OUT[1], GENERIC[0]\n"
    p <- text b p "DCL OUT[2].xy, GENERIC[1]\nDCL SAMP[0]\nDCL SAMP[1]\nDCL SAMP[2]\nDCL SAMP[3]\n"
    p <- text b p "DCL SAMP[4]\nDCL SAMP[5]\nDCL SAMP[6]\nDCL SAMP[7]\nDCL SVIEW[0], 2D, FLOAT\n"
    p <- text b p "DCL SVIEW[1], 2D, FLOAT\nDCL SVIEW[2], 2D, FLOAT\nDCL SVIEW[3], 2D, FLOAT\n"
    p <- text b p "DCL SVIEW[4], 2D, FLOAT\nDCL SVIEW[5], 2D, FLOAT\nDCL SVIEW[6], 2D, FLOAT\n"
    p <- text b p "DCL SVIEW[7], 2D, FLOAT\nDCL CONST[0..255]\nDCL TEMP[0..15]\nDCL TEMP[16..19]\n"
    p <- text b p "  0: TEX TEMP[0], IN[1].xyyy, SAMP[0], 2D\n"
    p <- text b p "  1: TEX TEMP[1], IN[1].xyyy, SAMP[1], 2D\n  2: ADD TEMP[2], TEMP[0], TEMP[1]\n"
    p <- text b p "  3: TEX TEMP[3], IN[1].xyyy, SAMP[2], 2D\n"
    p <- text b p "  4: TEX TEMP[4], IN[1].xyyy, SAMP[3], 2D\n  5: ADD TEMP[5], TEMP[3], TEMP[4]\n"
    p <- text b p "  6: ADD TEMP[6], TEMP[2], TEMP[5]\n  7: TEX TEMP[7], IN[1].xyyy, SAMP[4], 2D\n"
    p <- text b p "  8: TEX TEMP[8], IN[1].xyyy, SAMP[5], 2D\n  9: ADD TEMP[9], TEMP[7], TEMP[8]\n"
    p <- text b p " 10: TEX TEMP[10], IN[1].xyyy, SAMP[6], 2D\n"
    p <- text b p " 11: TEX TEMP[11], IN[1].xyyy, SAMP[7], 2D\n"
    p <- text b p " 12: ADD TEMP[12], TEMP[10], TEMP[11]\n 13: ADD TEMP[13], TEMP[9], TEMP[12]\n"
    p <- text b p " 14: ADD TEMP[14], TEMP[6], TEMP[13]\n 15: MUL TEMP[15], TEMP[14], CONST[255]\n"
    p <- text b p " 16: ADD OUT[0], IN[0], CONST[0]\n 17: MOV OUT[1].xy, IN[1].xyxx\n"
    p <- text b p " 18: MOV OUT[1].zw, TEMP[15].xxxy\n 19: MOV OUT[2].xy, TEMP[15].zwxx\n 20: END\n"

let private fragmentShader (b: byte[]) : unit =
    words b 312 [| 0x014B0401u; 2u; 1u; 0x00000516u; 151u; 0u |]
    let mutable p = 1272 // byte offset in the stream
    p <- text b p "FRAG\nPROPERTY FS_COLOR0_WRITES_ALL_CBUFS 1\n"
    p <- text b p "DCL IN[0], GENERIC[0], PERSPECTIVE\nDCL IN[1].xy, GENERIC[1], PERSPECTIVE\n"
    p <- text b p "DCL OUT[0], COLOR\nDCL SAMP[0]\nDCL SAMP[1]\nDCL SAMP[2]\nDCL SAMP[3]\n"
    p <- text b p "DCL SAMP[4]\nDCL SAMP[5]\nDCL SAMP[6]\nDCL SAMP[7]\nDCL SVIEW[0], 2D, FLOAT\n"
    p <- text b p "DCL SVIEW[1], 2D, FLOAT\nDCL SVIEW[2], 2D, FLOAT\nDCL SVIEW[3], 2D, FLOAT\n"
    p <- text b p "DCL SVIEW[4], 2D, FLOAT\nDCL SVIEW[5], 2D, FLOAT\nDCL SVIEW[6], 2D, FLOAT\n"
    p <- text b p "DCL SVIEW[7], 2D, FLOAT\nDCL CONST[0..255]\nDCL TEMP[0..18]\nDCL TEMP[19..22]\n"
    p <- text b p "  0: MOV TEMP[0].xy, IN[0].zwxx\n  1: MOV TEMP[0].zw, IN[1].xxxy\n"
    p <- text b p "  2: ADD TEMP[1], CONST[0], TEMP[0]\n  3: MOV TEMP[2].xy, IN[0].xyxx\n"
    p <- text b p "  4: TEX TEMP[3], TEMP[2].xyxx, SAMP[0], 2D\n"
    p <- text b p "  5: TEX TEMP[4], TEMP[2].xyxx, SAMP[1], 2D\n"
    p <- text b p "  6: ADD TEMP[5], TEMP[3], TEMP[4]\n"
    p <- text b p "  7: TEX TEMP[6], TEMP[2].xyxx, SAMP[2], 2D\n"
    p <- text b p "  8: TEX TEMP[7], TEMP[2].xyxx, SAMP[3], 2D\n"
    p <- text b p "  9: ADD TEMP[8], TEMP[6], TEMP[7]\n 10: ADD TEMP[9], TEMP[5], TEMP[8]\n"
    p <- text b p " 11: TEX TEMP[10], TEMP[2].xyxx, SAMP[4], 2D\n"
    p <- text b p " 12: TEX TEMP[11], TEMP[2].xyxx, SAMP[5], 2D\n"
    p <- text b p " 13: ADD TEMP[12], TEMP[10], TEMP[11]\n"
    p <- text b p " 14: TEX TEMP[13], TEMP[2].xyxx, SAMP[6], 2D\n"
    p <- text b p " 15: TEX TEMP[14], TEMP[2].xyxx, SAMP[7], 2D\n"
    p <- text b p " 16: ADD TEMP[15], TEMP[13], TEMP[14]\n 17: ADD TEMP[16], TEMP[12], TEMP[15]\n"
    p <- text b p " 18: ADD TEMP[17], TEMP[9], TEMP[16]\n 19: MUL TEMP[18], TEMP[17], CONST[255]\n"
    p <- text b p " 20: ADD OUT[0], TEMP[1], TEMP[18]\n 21: END\n"

let private submit () : byte[] =
    let b = frame 4u 37 0 12280
    vertexShader b
    fragmentShader b
    // create sub-context
    words b 0 [| 0x0001001Du; 1u |]
    // set sub-context
    words b 2 [| 0x0001001Cu; 1u |]
    // link shaders
    words b 644 [| 0x00060034u; 1u; 2u; 0u; 0u; 0u; 0u |]
    // create surface
    words b 651 [| 0x00050801u; 3u; 1u; 67u; 0u; 0u |]
    // framebuffer
    words b 657 [| 0x00030005u; 1u; 0u; 3u |]
    // framebuffer without attachments
    words b 661 [| 0x00020026u; 0x00180020u; 0u |]
    // clear
    words b 664 [| 0x00080007u; 4u; 0u; 0u; 0x3F800000u; 0x3F800000u; 0u; 0x3FF00000u; 0u |]
    // create depth/stencil
    words b 673 [| 0x00050301u; 4u; 0u; 0u; 0u; 0u |]
    // bind depth/stencil
    words b 679 [| 0x00010302u; 4u |]
    // bind shader
    words b 681 [| 0x0002001Fu; 2u; 1u |]
    // bind shader
    words b 684 [| 0x0002001Fu; 1u; 0u |]
    // polygon stipple
    words b 687 [| 0x00200016u |]
    fill b 688 32 0xFFFFFFFFu
    // blend color
    words b 720 [| 0x0004000Eu; 0u; 0u; 0u; 0u |]
    // create sampler view
    words b 725 [| 0x00060601u; 5u; 10u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 732 [| 0x00060601u; 6u; 11u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 739 [| 0x00060601u; 7u; 12u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 746 [| 0x00060601u; 8u; 13u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 753 [| 0x00060601u; 9u; 14u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 760 [| 0x00060601u; 10u; 15u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 767 [| 0x00060601u; 11u; 16u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 774 [| 0x00060601u; 12u; 17u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // sampler views
    words b 781 [| 0x000A000Au; 0u; 0u; 5u; 6u; 7u; 8u; 9u; 10u; 11u; 12u |]
    // create sampler view
    words b 792 [| 0x00060601u; 13u; 2u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 799 [| 0x00060601u; 14u; 3u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 806 [| 0x00060601u; 15u; 4u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 813 [| 0x00060601u; 16u; 5u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 820 [| 0x00060601u; 17u; 6u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 827 [| 0x00060601u; 18u; 7u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 834 [| 0x00060601u; 19u; 8u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // create sampler view
    words b 841 [| 0x00060601u; 20u; 9u; 0x02000043u; 0u; 0u; 0x00000688u |]
    // sampler views
    words b 848 [| 0x000A000Au; 1u; 0u; 13u; 14u; 15u; 16u; 17u; 18u; 19u; 20u |]
    // create sampler state
    words b 859 [| 0x00090701u; 21u; 0x000B1012u; 0u; 0u; 0x447A0000u; 0u; 0u; 0u; 0u |]
    // sampler states
    words b 869 [| 0x000A0012u; 0u; 0u; 21u; 21u; 21u; 21u; 21u; 21u; 21u; 21u |]
    // sampler states
    words b 880 [| 0x000A0012u; 1u; 0u; 21u; 21u; 21u; 21u; 21u; 21u; 21u; 21u |]
    // create blend
    words b 891 [| 0x000B0101u; 22u; 0u; 0u; 0x78000000u; 0u; 0u; 0u; 0u; 0u; 0u; 0u |]
    // bind blend
    words b 903 [| 0x00010102u; 22u |]
    // create rasterizer
    words b 905 [| 0x00090201u; 23u; 0x200000C2u; 0x3F800000u; 0u; 0x0000FFFFu; 0x3F800000u; 0u |]
    words b 913 [| 0u; 0u |]
    // bind rasterizer
    words b 915 [| 0x00010202u; 23u |]
    // min samples
    words b 917 [| 0x00010021u; 1u |]
    // viewport
    words b 919 [| 0x00070004u; 0u; 0x41800000u; 0x41400000u; 0x3F000000u; 0x41800000u |]
    words b 925 [| 0x41400000u; 0x3F000000u |]
    // constants, zero if not set here
    words b 927 [| 0x0402000Cu |]
    words b 1950 [| 0x3F800000u; 0u; 0x3F800000u; 0x3F800000u |]
    // constants, zero if not set here
    words b 1954 [| 0x0402000Cu; 1u |]
    words b 2978 [| 0x3F800000u; 0x3F800000u; 0x3F800000u |]
    // tessellation state
    words b 2981 [| 0x00060020u; 0x3F800000u; 0x3F800000u; 0x3F800000u; 0x3F800000u; 0x3F800000u |]
    words b 2987 [| 0x3F800000u |]
    // atomic buffers
    words b 2988 [| 0x00310028u |]
    // create vertex elements
    words b 3038 [| 0x00090501u; 24u; 0u; 0u; 0u; 31u; 0u; 0u; 1u; 31u |]
    // bind vertex elements
    words b 3048 [| 0x00010502u; 24u |]
    // vertex buffers
    words b 3050 [| 0x00060006u; 32u; 0u; 18u; 32u; 16u; 18u |]
    // draw
    words b 3057 [| 0x000C0008u; 0u; 3u; 4u; 0u; 1u; 0u; 0u; 0u; 0u; 0u; 2u; 0u |]
    b

// ---- workload ----------------------------------------------------------------

let requests () : byte[][] =
    let all = Array.zeroCreate<byte[]> 39
    all.[0] <- frame 1u 1 0 0 // OPEN
    for id = 1 to 18 do all.[id] <- attach id
    for id = 2 to 18 do all.[17 + id] <- write id
    all.[36] <- submit ()
    all.[37] <- frame 5u 38 1 0 // READ
    all.[38] <- frame 7u 39 0 0 // CLOSE
    all

// The target's 32 * 24 pixels, all of one opaque color.
let expected () : byte[] =
    let b = Array.zeroCreate<byte> 3072
    for i = 0 to 767 do
        b.[4 * i] <- 0x64uy
        b.[4 * i + 1] <- 0x64uy
        b.[4 * i + 2] <- 0x10uy
        b.[4 * i + 3] <- 0xFFuy
    b
