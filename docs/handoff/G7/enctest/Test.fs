/// Standalone check of the AVC encoder: encode synthetic frames with our own
/// SPS/PPS/slice headers, write stream + recon; ffmpeg decodes and the
/// caller compares decode == recon (byte exact).
module Test
open System
open System.IO
open FakeGpu.Media.AvcBits
open FakeGpu.Media.AvcEnc

let nal (w: BitWriter) (refIdc: int) (typ: int) =
    w.Ep <- false
    w.AlignZero()
    for b in [ 0uy; 0uy; 0uy; 1uy ] do w.PutByte b
    w.ResetEp()
    w.U(8, uint32 ((refIdc <<< 5) ||| typ))
    w.Ep <- true

let sps (w: BitWriter) (high: bool) (wMb: int) (hMb: int) =
    nal w 3 7
    w.U(8, (if high then 100u else 77u)); w.U(8, 0u); w.U(8, 40u); w.Ue 0
    if high then (w.Ue 1; w.Ue 0; w.Ue 0; w.Bit 0; w.Bit 0)
    w.Ue 0; w.Ue 2; w.Ue 1; w.Bit 0; w.Ue(wMb - 1); w.Ue(hMb - 1); w.Bit 1; w.Bit 1; w.Bit 0; w.Bit 0
    w.Trailing()

let pps (w: BitWriter) (high: bool) (cabac: bool) (cqo: int) (cqo2: int) (t8: bool) =
    nal w 3 8
    w.Ue 0; w.Ue 0; w.Bit(if cabac then 1 else 0); w.Bit 0; w.Ue 0; w.Ue 0; w.Ue 0; w.Bit 0; w.U(2, 0u)
    w.Se 0; w.Se 0; w.Se cqo; w.Bit 1; w.Bit 0; w.Bit 0
    if high then (w.Bit(if t8 then 1 else 0); w.Bit 0; w.Se cqo2)
    w.Trailing()

[<EntryPoint>]
let main argv =
    let outDir = argv.[0]
    let wPx, hPx, frames = int argv.[1], int argv.[2], int argv.[3]
    let qp = int argv.[4]
    let cabac = argv.[5] = "cabac"
    let high = argv.Length > 6 && argv.[6] = "high"
    let slices = if argv.Length > 7 then int argv.[7] else 1
    let dbk = if argv.Length > 8 then int argv.[8] else 0
    let cqo, cqo2 = (if high then -2, 3 else 1, 1)
    let wMb, hMb = wPx / 16, hPx / 16
    let w = BitWriter()
    sps w high wMb hMb
    pps w high cabac cqo cqo2 high
    let recOut = new FileStream(Path.Combine(outDir, "rec.yuv"), FileMode.Create)
    let srcOut = new FileStream(Path.Combine(outDir, "src.yuv"), FileMode.Create)
    let mutable refPic : Pic = Unchecked.defaultof<_>
    let rnd = Random(1)
    let noise = Array.init (wPx * hPx) (fun _ -> rnd.Next(0, 24))
    for f in 0 .. frames - 1 do
        let src = Pic(wPx, hPx)
        let srcFile = Environment.GetEnvironmentVariable "ENC_SRC"
        if not (String.IsNullOrEmpty srcFile) then
            use fsrc = File.OpenRead srcFile
            fsrc.Seek(int64 f * int64 (wPx * hPx * 3 / 2), SeekOrigin.Begin) |> ignore
            fsrc.ReadExactly(src.Y); fsrc.ReadExactly(src.Cb); fsrc.ReadExactly(src.Cr)
        else
          for y in 0 .. hPx - 1 do
            for x in 0 .. wPx - 1 do
                let xs = x + 3 * f
                let v = (xs * 255 / wPx + (if (xs / 24 + y / 24) % 2 = 0 then 40 else 0) + noise.[y * wPx + x] + (y * 2) % 37) % 256
                src.Y.[y * wPx + x] <- byte v
          for y in 0 .. hPx / 2 - 1 do
            for x in 0 .. wPx / 2 - 1 do
                src.Cb.[y * wPx / 2 + x] <- byte ((x * 2 + f * 5) % 256)
                src.Cr.[y * wPx / 2 + x] <- byte ((y * 3 + 100 + (x / 8) * 9) % 256)
        let rec' = Pic(wPx, hPx)
        rec'.Id <- f + 1
        let fs = FrameState(wMb, hMb)
        let kind = if f = 0 then SliceI else SliceP
        let n = wMb * hMb
        for s in 0 .. slices - 1 do
            let first, last = n * s / slices, n * (s + 1) / slices
            let idr = f = 0
            nal w 3 (if idr then 5 else 1)
            w.Ue first; w.Ue(if kind = SliceI then 7 else 5); w.Ue 0; w.U(4, uint32 (f % 16))
            if idr then w.Ue 0
            if kind = SliceP then (w.Bit 0; w.Bit 0)
            if idr then (w.Bit 0; w.Bit 0) else w.Bit 0
            if cabac && kind = SliceP then w.Ue(f % 3)
            w.Se(qp - 26)
            w.Ue dbk
            if dbk <> 1 then (w.Se 1; w.Se -1)
            let cfg =
                { Kind = kind; Qp = qp; FirstMb = first; EndMb = last; Cabac = cabac; CabacInitIdc = f % 3
                  DisableDbk = dbk; AlphaOffsetDiv2 = 1; BetaOffsetDiv2 = -1; NumRefL0 = 1
                  ChromaQpOffset = cqo; ChromaQpOffset2 = (if high then cqo2 else cqo); Transform8x8Mode = high
                  ConstrainedIntra = false; AllowIntraInP = true }
            let e = Encoder(fs, src, rec', [| refPic |], cfg, s, w)
            e.Run()
            eprintfn "frame %d slice %d: intra %d inter %d skip %d" f s e.Stats.IntraMbs e.Stats.InterMbs e.Stats.SkipMbs
        deblock fs rec'
        recOut.Write(rec'.Y); recOut.Write(rec'.Cb); recOut.Write(rec'.Cr)
        srcOut.Write(src.Y); srcOut.Write(src.Cb); srcOut.Write(src.Cr)
        refPic <- rec'
    recOut.Close(); srcOut.Close()
    File.WriteAllBytes(Path.Combine(outDir, "out.h264"), w.Bytes.ToArray())
    0
