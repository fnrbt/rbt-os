/// gkpgen: compile the compositor kernels with ../gpu's Gen12 backend, check
/// each on the Gen12 EU emulator (strict SWSB) against the CPU reference
/// (Ref.fs) over random surfaces/rects/tilings/formats, then write
/// os/gkp_comp.fs.  Usage: gkpgen <out.fs> <gpu-fingerprint> [cases]
module GkpGen.Program

open System
open System.Text
open Gpu.Ir
open Gpu.Intel
open GkpGen.Ref

let checkDisasm (code: byte[]) =
    let errs = Collections.Generic.List<string>()
    for k in 0 .. code.Length / 16 - 1 do
        let w0 = BitConverter.ToUInt64(code, 16 * k)
        let w1 = BitConverter.ToUInt64(code, 16 * k + 8)
        let inst = Gen12Decode.decodeInst Gen12Types.gfx12 w0 w1 errs
        if Gen12Encode.encodeInst inst <> (w0, w1) then errs.Add(sprintf "inst %d does not round-trip" k)
    let text = Gen12Print.disassemble Gen12Types.gfx12 Gen12Print.PrintFlags.None code
    if text.Contains "illegal" then errs.Add "illegal instruction in disassembly"
    if errs.Count > 0 then failwithf "disasm: %s" (String.Join("; ", errs))

let compile (k: Kernel) =
    let tryAt simd =
        match Gpu.IntelBackend.compileKernelWith { Simd = simd; MaxGrf = 0 } k with
        | Ok g when g.Spills = 0 -> Some g
        | Ok _ -> None
        | Error e -> failwithf "%s: compile: %s" k.Name e
    let g = match tryAt 16 with Some g -> g | None -> (match tryAt 8 with Some g -> g | None -> failwithf "%s spills at SIMD8" k.Name)
    let bytes = Gen12Package.write (Gpu.IntelBackend.toPackage k g)
    match Gen12Package.read bytes with
    | Error e -> failwithf "%s: package: %s" k.Name e
    | Ok p -> checkDisasm p.Isa; (g, bytes, p)

// ---- random cases ---------------------------------------------------------

let bppOf f = match f &&& 255 with 3 -> 2 | 4 -> 1 | _ -> 4

let mkSurf (r: Random) (fmt: int) (w: int) (h: int) =
    let bpp = bppOf fmt
    let tiled = (fmt >>> 8) = 1
    let pitch = if tiled then ((w * bpp + 511) / 512) * 512 else w * bpp + 4 * r.Next(0, 5)
    let rows = if tiled then ((h + 7) / 8) * 8 else h
    let data = Array.zeroCreate<byte> (pitch * rows)
    r.NextBytes data
    { Data = data; Pitch = pitch; Fmt = fmt; W = w; H = h }

/// Premultiplied-valid ARGB pixels (c <= A) for blend sources, so the
/// min(255, ..) clamp is exercised only where intended.
let premulify (r: Random) (s: Surf) =
    if bppOf s.Fmt = 4 && r.Next(2) = 0 then
        for i in 0 .. s.Data.Length / 4 - 1 do
            let a = s.Data.[4 * i + 3]
            for c in 0 .. 2 do s.Data.[4 * i + c] <- byte (int s.Data.[4 * i + c] * int a / 255)

type Case = { Id: int; Surfs: Surf[]; P: int[] }

let mkCase (r: Random) (id: int) : Case =
    let fmt32 () = (1 + r.Next(2)) ||| ((if r.Next(2) = 0 then 1 else 0) <<< 8)
    let dw, dh = 8 + r.Next(90), 1 + r.Next(40)
    let d = mkSurf r (fmt32 ()) dw dh
    let rw, rh = 1 + r.Next(dw), 1 + r.Next(dh)
    let X, Y = r.Next(dw - rw + 1), r.Next(dh - rh + 1)
    let p = Array.zeroCreate 32
    p.[0] <- X; p.[1] <- Y; p.[2] <- rw; p.[3] <- rh
    let srcFor fmt =
        let sw, sh = rw + r.Next(20), rh + r.Next(20)
        let s = mkSurf r fmt sw sh
        p.[16] <- r.Next(sw - rw + 1); p.[17] <- r.Next(sh - rh + 1)
        s
    let surfs =
        match id with
        | 1 -> p.[16] <- r.Next(); [| d |]
        | 2 -> [| d; srcFor (fmt32 ()) |]
        | 3 ->
            let s = srcFor (fmt32 ())
            premulify r s
            p.[18] <- (match r.Next(3) with 0 -> 255 | 1 -> 0 | _ -> r.Next(256))
            [| d; s |]
        | 4 ->
            let sw, sh = 1 + r.Next(80), 1 + r.Next(50)
            let s = mkSurf r (fmt32 ()) sw sh
            let x0, y0 = r.Next(sw), r.Next(sh)
            let x1, y1 = x0 + r.Next(sw - x0), y0 + r.Next(sh - y0)
            p.[16] <- r.Next(-3 * 65536, sw * 65536)
            p.[17] <- r.Next(-3 * 65536, sh * 65536)
            p.[18] <- r.Next(1, 4 * 65536)
            p.[19] <- r.Next(1, 4 * 65536)
            p.[20] <- x0; p.[21] <- y0; p.[22] <- x1; p.[23] <- y1
            [| d; s |]
        | 5 ->
            let f = 1 + r.Next(4)
            let s = srcFor (f ||| ((if r.Next(2) = 0 then 1 else 0) <<< 8))
            p.[18] <- r.Next()
            [| d; s |]
        | 6 ->
            let s = srcFor (4 ||| ((if r.Next(2) = 0 then 1 else 0) <<< 8))
            let a = r.Next(256)
            p.[18] <- (a <<< 24) ||| (r.Next(a + 1) <<< 16) ||| (r.Next(a + 1) <<< 8) ||| r.Next(a + 1)
            [| d; s |]
        | 8 ->
            // Y plane (R8), UV plane (R8, H/2 rows), BGRA source
            let tile () = (if r.Next(2) = 0 then 1 else 0) <<< 8
            let w = 4 * (2 + r.Next(30))
            let h = 2 * (1 + r.Next(20))
            let yp = mkSurf r (4 ||| tile ()) w h
            let uvp = mkSurf r (4 ||| tile ()) w (h / 2)
            let rw = 4 * (1 + r.Next(w / 4))
            let rh = 2 * (1 + r.Next(h / 2))
            p.[0] <- 4 * r.Next((w - rw) / 4 + 1); p.[1] <- 2 * r.Next((h - rh) / 2 + 1); p.[2] <- rw; p.[3] <- rh
            let s = mkSurf r (fmt32 () ) (rw + r.Next(10)) (rh + r.Next(10))
            p.[16] <- r.Next(s.W - rw + 1); p.[17] <- r.Next(s.H - rh + 1)
            [| yp; uvp; s |]
        | 9 ->
            let tile () = (if r.Next(2) = 0 then 1 else 0) <<< 8
            let w = 4 * (2 + r.Next(30))
            let h = 2 * (1 + r.Next(20))
            let yp = mkSurf r (4 ||| tile ()) w h
            let uvp = mkSurf r (4 ||| tile ()) w (h / 2)
            let rw = 4 * (1 + r.Next(w / 4))
            let rh = 2 * (1 + r.Next(h / 2))
            p.[0] <- 4 * r.Next((w - rw) / 4 + 1); p.[1] <- 2 * r.Next((h - rh) / 2 + 1); p.[2] <- rw; p.[3] <- rh
            let sw = 2 * rw + 4 * r.Next(8)
            let sh = 2 * rh + 2 * r.Next(8)
            let sy = mkSurf r (4 ||| tile ()) sw sh
            let suv = mkSurf r (4 ||| tile ()) sw (sh / 2)
            p.[16] <- 4 * r.Next((sw - 2 * rw) / 4 + 1); p.[17] <- 2 * r.Next((sh - 2 * rh) / 2 + 1)
            [| yp; uvp; sy; suv |]
        | 10 ->
            let tile () = (if r.Next(2) = 0 then 1 else 0) <<< 8
            let w = 4 * (2 + r.Next(30))
            let h = 1 + r.Next(60)
            let m = mkSurf r (4 ||| tile ()) w h
            let rw = 4 * (1 + r.Next(w / 4))
            let rh = 1 + r.Next(h)
            p.[0] <- 4 * r.Next((w - rw) / 4 + 1); p.[1] <- r.Next(h - rh + 1); p.[2] <- rw; p.[3] <- rh
            p.[16] <- r.Next(-8, w); p.[17] <- r.Next(-8, h)
            p.[18] <- r.Next(0, w + 8); p.[19] <- r.Next(0, h + 8)
            p.[20] <- (match r.Next(3) with 0 -> 0 | 1 -> r.Next(0, 40) | _ -> 8)
            [| m |]
        | 11 | 12 ->
            let tile () = (if r.Next(2) = 0 then 1 else 0) <<< 8
            let w = 4 * (2 + r.Next(30))
            let h = 1 + r.Next(40)
            let d = mkSurf r (4 ||| tile ()) w h
            let rw = 4 * (1 + r.Next(w / 4))
            let rh = 1 + r.Next(h)
            p.[0] <- 4 * r.Next((w - rw) / 4 + 1); p.[1] <- r.Next(h - rh + 1); p.[2] <- rw; p.[3] <- rh
            let sw = rw + (if r.Next(2) = 0 then 4 * r.Next(20) else r.Next(20))
            let sh = rh + r.Next(40)
            let src0 = mkSurf r (4 ||| tile ()) sw sh
            // linear R8 source pitch rounded up to a multiple of 4 (ABI)
            let pp = (src0.Pitch + 3) &&& ~~~3
            let src =
                if pp = src0.Pitch then src0
                else { src0 with Pitch = pp; Data = Array.init (pp * sh) (fun _ -> byte (r.Next 256)) }
            p.[16] <- 4 * r.Next((sw - rw) / 4 + 1); p.[17] <- r.Next(sh - rh + 1)
            let rad = (match r.Next(4) with 0 -> 0 | 1 -> 24 | _ -> r.Next(1, 25))
            let wt, M, S, rnd = Ref.blurTable rad
            p.[18] <- M; p.[19] <- S; p.[20] <- rnd
            let tb = Array.zeroCreate<byte> 208
            Buffer.BlockCopy(wt, 0, tb, 0, 208)
            [| d; src; { Data = tb; Pitch = 208; Fmt = 0; W = 52; H = 1 } |]
        | 7 ->
            let a = r.Next(256)
            p.[16] <- (a <<< 24) ||| (r.Next(a + 1) <<< 16) ||| (r.Next(a + 1) <<< 8) ||| r.Next(a + 1)
            p.[17] <- (match r.Next(3) with 0 -> 255 | 1 -> 0 | _ -> r.Next(256))
            [| d |]
        | _ -> failwith "id"
    for i in 0 .. surfs.Length - 1 do
        let s = surfs.[i]
        p.[4 + i] <- s.Pitch; p.[8 + i] <- s.Fmt; p.[12 + i] <- s.W ||| (s.H <<< 16)
    { Id = id; Surfs = surfs; P = p }

let runEmu (pkg: Gen12Package.Package) (c: Case) : byte[] * string option =
    let d = Gpu.IntelTests.Dispatch(Gpu.IntelBackendTests.packageInfo pkg)
    let vas = c.Surfs |> Array.mapi (fun i s -> d.BindBuffer i (Array.copy s.Data))
    let pb = Array.zeroCreate<byte> 128
    Buffer.BlockCopy(c.P, 0, pb, 0, 128)
    d.BindBuffer 4 pb |> ignore
    let lw, lh = (if c.Id = 8 || c.Id = 9 then c.P.[2] / 4, c.P.[3] / 2 elif c.Id >= 10 then c.P.[2] / 4, c.P.[3] else c.P.[2], c.P.[3])
    let gx = (lw + Kernels.LX - 1) / Kernels.LX
    let gy = (lh + Kernels.LY - 1) / Kernels.LY
    match d.Run (gx, gy, 1) with
    | Error e -> ([||], Some e)
    | Ok _ ->
        let outs = if c.Id = 8 || c.Id = 9 then [ 0; 1 ] else [ 0 ]
        (Array.concat [ for i in outs -> d.Mem.Get vas.[i] c.Surfs.[i].Data.Length ], None)

let testKernel (id: int) (pkg: Gen12Package.Package) (n: int) (tol: int) =
    let r = Random(1000 + id)
    let mutable fails = 0
    let mutable maxDiff = 0
    let mutable changed = 0
    for k in 1 .. n do
        let c = mkCase r id
        let ex = c.Surfs |> Array.map (fun s -> { s with Data = Array.copy s.Data })
        Ref.run id ex c.P
        let nOut = if id = 8 || id = 9 then 2 else 1
        let exp = { Data = Array.concat [ for i in 0 .. nOut - 1 -> ex.[i].Data ]; Pitch = 0; Fmt = 0; W = 0; H = 0 }
        let orig = Array.concat [ for i in 0 .. nOut - 1 -> c.Surfs.[i].Data ]
        let got, err = runEmu pkg c
        match err with
        | Some e ->
            if fails < 3 then eprintfn "  %s case %d: emu error %s" pkg.Name k e
            fails <- fails + 1
        | None ->
            let mutable bad = 0
            for i in 0 .. got.Length - 1 do
                if got.[i] <> orig.[i] then changed <- changed + 1
                let df = abs (int got.[i] - int exp.Data.[i])
                if df > maxDiff then maxDiff <- df
                if df > tol then
                    if bad = 0 && fails < 3 then
                        eprintfn "  %s case %d: byte %d exp %02x got %02x (P=%A)" pkg.Name k i exp.Data.[i] got.[i] c.P
                    bad <- bad + 1
            if bad > 0 then fails <- fails + 1
    // the kernel must actually write: a no-op kernel would match nothing
    if changed = 0 then
        eprintfn "  %s: no destination byte changed in %d cases" pkg.Name n
        fails <- fails + 1
    (fails, maxDiff, changed)

[<EntryPoint>]
let main argv =
    if argv.Length < 2 then
        eprintfn "usage: gkpgen <out.fs> <gpu-fingerprint> [cases]"
        2
    else
    let cases = if argv.Length > 2 then int argv.[2] else 40
    let mutable rc = 0
    let fs = StringBuilder()
    let line (s: string) = fs.AppendLine s |> ignore
    line "// GENERATED by scripts/gkpgen (track G4): DO NOT EDIT. Regenerate with"
    line "// scripts/gkpgen/regen.sh (checks the gpu/ pin below, then diffs)."
    line (sprintf "// gpu-fingerprint: %s" argv.[1])
    line "//"
    line "// Compositor GPU kernels as GKP v1 packages (gpu/docs/gkp.md), compiled"
    line "// from gpu/'s IR by its Gen12 (Xe-LP) backend and checked on its EU"
    line "// emulator (strict SWSB) against the CPU reference (os/gk_ref.fs mirrors it)."
    line "//"
    line "// Kernel ABI (agreed with J3 = GT proc, J = compositor):"
    line "//   BTI 0..3 = surfaces S0..S3, RAW buffers bound over the whole BO from"
    line "//            Off (S0 = destination). X-tiled surfaces: rows rounded up to 8."
    line "//   BTI 4    = params, 32 dwords:"
    line "//     dw0..3 X Y RW RH (dest rect, px) | dw4..7 pitch S0..S3 (bytes)"
    line "//     dw8..11 fmt S0..S3 = fmt | tiling<<8 (fmt 1 XRGB8888, 2 ARGB8888"
    line "//       premultiplied, 3 RGB565, 4 R8; tiling 0 linear, 1 X: 512 B x 8 rows,"
    line "//       4 KiB tiles, no swizzle) | dw12..15 W|H<<16 S0..S3 | dw16..23 P0..P7"
    line "//   Walker: 2D; X dim = ceil(RW/LOCAL_X), Y dim = ceil(RH/LOCAL_Y) (package"
    line "//   header dwords 8, 9); lanes outside RW x RH do nothing."
    line "//   Pixels: u32 0xAARRGGBB little endian (BGRA8888 in memory). An XRGB"
    line "//   surface reads as A=255 and is written with A=0xFF."
    line "//   div255(x) = (t + (t>>8)) >> 8, t = x + 128; scaleBy(v,a)_c = div255(v_c*a)"
    line "//   over(s,d)_c = min(255, s_c + div255(d_c * (255 - s_A)))"
    line "// Kernels (id, name: params):"
    line "//   1 fill:       S0 <- P0"
    line "//   2 copy:       S0 <- S1 at (P0+i, P1+j)"
    line "//   3 over:       S0 <- over(scaleBy(S1 at (P0+i,P1+j), P2 = global alpha), S0)"
    line "//   4 scale:      bilinear from S1: sample (P0 + i*P2, P1 + j*P3) in 16.16"
    line "//                 (signed, arithmetic >>), taps clamped to [P4..P6] x [P5..P7];"
    line "//                 wx = (fx>>8)&255; top = a*(256-wx) + b*wx (same for bottom);"
    line "//                 out = (top*(256-wy) + bot*wy + 32768) >> 16"
    line "//   5 convert:    S1 fmt 1/2 copy, 3 RGB565 (r<<3|r>>2, g<<2|g>>4, A=255),"
    line "//                 4 R8 m: scaleBy(P2 colour, m); source at (P0+i, P1+j)"
    line "//   6 over_mask:  S0 <- over(scaleBy(P2 colour, S1 R8 at (P0+i,P1+j)), S0)"
    line "//   7 over_solid: S0 <- over(scaleBy(P0 colour, P1 = global alpha), S0)"
    line "//   8 bgra_nv12:  BT.709 limited: S2 BGRA at (P0+i, P1+j) -> S0 Y (R8),"
    line "//                 S1 NV12 UV (R8 bytes U,V; UV row = (Y+j)/2, byte X+2k);"
    line "//                 Y = ((47R+157G+16B+128)>>8)+16, U = ((-26R-87G+112B+128)>>8)+128,"
    line "//                 V = ((112R-102G-10B+128)>>8)+128 (>> arithmetic), chroma from the"
    line "//                 2x2 average (sum+2)>>2; X, RW % 4 = 0, Y, RH even; walker over"
    line "//                 (RW/4) x (RH/2) lanes (a ceil(RW/LOCAL_X) x ceil(RH/LOCAL_Y) walker also works)"
    line "//   9 nv12_half:  2:1 box NV12 -> NV12: S2/S3 = source Y/UV, S0/S1 = dest Y/UV;"
    line "//                 dest Y (X+i, Y+j) = (sum of source Y 2x2 at (P0+2i, P1+2j) + 2) >> 2,"
    line "//                 dest U/V likewise from the source 2x2 chroma samples (UV row"
    line "//                 P1/2 + 2j'); X, RW, P0 % 4 = 0, Y, RH, P1 even; lanes as id 8"
    line "//  10 rrect_mask: S0 R8 <- coverage of the rounded rect at P0,P1 size P2 x P3,"
    line "//                 corner radius P4 (clamped to [0, min(32, w/2, h/2)]); 16x16 samples at"
    line "//                 ((2s+1)/32) px; inside: ax^2 + ay^2 <= (32r)^2 with ax = max(0,"
    line "//                 32r-u, u-(32w-32r)) (ay likewise), u,v in 1/32 px from the origin,"
    line "//                 0 <= u < 32w, 0 <= v < 32h; out = (n*255 + 128) >> 8; X, RW % 4 = 0"
    line "//  11 blur_h_r8 / 12 blur_v_r8: S0 R8 <- S1 R8 at (P0+i, P1+j) convolved with"
    line "//                 S2 = 52 dwords w[t+24], t = -24..24 (x or y), source clamped to"
    line "//                 S1's W x H; out = min(255, (acc*P2 + P4) >> P3) (32-bit unsigned);"
    line "//                 X, RW, P0, S1 pitch % 4 = 0.  Tables: squared tent w = (r+1-|t|)^2, |t| <= r,"
    line "//                 P3 = 23, P2 = (2^23 + sum/2) / sum, P4 = 2^22 (gkrBlurTable)"
    line "// (i, j) = position in the dest rect; (X+i, Y+j) = dest pixel."
    line "[<AutoOpen>]"
    line "module GkpComp"
    line ""
    let names = Collections.Generic.List<int * string>()
    for (id, k) in Kernels.all () do
        let (g, bytes, pkg) = compile k
        let tol = if id = 4 then 1 else 0
        let fails, maxDiff, changed = testKernel id pkg cases tol
        printfn "%-18s id %d  SIMD%d  %4d insts  %5d bytes  emu cases %d  fails %d  max |diff| %d  bytes written %d"
            k.Name id g.Simd (g.Code.Length / 16) bytes.Length cases fails maxDiff changed
        if fails > 0 then rc <- 1
        let ws = Array.init (bytes.Length / 4) (fun i -> BitConverter.ToUInt32(bytes, 4 * i))
        line (sprintf "let %s : int64[] = [| %s |]" k.Name (String.Join(";", ws |> Array.map (fun w -> sprintf "%dL" w))))
        names.Add((id, k.Name))
    line ""
    line "let GKC_FILL = 1"
    line "let GKC_COPY = 2"
    line "let GKC_OVER = 3"
    line "let GKC_SCALE = 4"
    line "let GKC_CONVERT = 5"
    line "let GKC_OVER_MASK = 6"
    line "let GKC_OVER_SOLID = 7"
    line "let GKC_BGRA_NV12 = 8"
    line "let GKC_NV12_HALF = 9"
    line "let GKC_RRECT_MASK = 10"
    line "let GKC_BLUR_H_R8 = 11"
    line "let GKC_BLUR_V_R8 = 12"
    line "let GKC_COUNT = 12"
    line ""
    line "/// Package for kernel id (1..GKC_COUNT), or an empty array."
    line "let gkpCompById (id: int) : int64[] ="
    for (id, name) in names do
        line (sprintf "    %s id = %d then %s" (if id = 1 then "if" else "elif") id name)
    line "    else [||]"
    if rc = 0 then
        IO.File.WriteAllText(argv.[0], fs.ToString())
        printfn "wrote %s" argv.[0]
    else eprintfn "FAILED: not writing %s" argv.[0]
    rc
