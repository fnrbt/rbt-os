// Cross-language RWL1 byte-vector interop test:
//   C11 guest header: user/linux-guest/rbt_vsock_proto.h
//   F# host codec:    /home/dave/Dev/rbt-composit/src/VsockWaylandTransport.fs
//
// Strictly read-only against ../rbt-composit. Compiles a scratch C11 helper in
// a temp directory, checks C->F# decode, F#->C decode, exact byte-for-byte wire
// parity in both directions, streaming 1-byte feeding, and negative error parity.

#r "/home/dave/.nuget/packages/rbt.unicode.core/0.1.7/lib/net10.0/Rbt.Unicode.Core.dll"
#r "/home/dave/.nuget/packages/rbt.bidi.core/0.1.7/lib/net10.0/Rbt.Bidi.Core.dll"
#r "/home/dave/.nuget/packages/rbt.opentype.core/0.1.7/lib/net10.0/Rbt.OpenType.Core.dll"
#r "/home/dave/.nuget/packages/rbt.shaper.core/0.1.7/lib/net10.0/Rbt.Shaper.Core.dll"
#r "/home/dave/.nuget/packages/rbt.text.engine/0.1.7/lib/net10.0/Rbt.Text.Engine.dll"
#r "/home/dave/.nuget/packages/rbt.renderer/0.1.17/lib/net10.0/Rbt.Renderer.dll"
#r "/home/dave/.nuget/packages/rbt.wisp/0.2.6-tk86.2/lib/net10.0/Rbt.Wisp.dll"
#load "/home/dave/Dev/rbt-composit/src/Shell/Services.fs"
#load "/home/dave/Dev/rbt-composit/src/Shell/Theme.fs"
#load "/home/dave/Dev/rbt-composit/src/ScenePolicy.fs"
#load "/home/dave/Dev/rbt-composit/src/WindowDecorations.fs"
#load "/home/dave/Dev/rbt-composit/src/VsockWaylandTransport.fs"

open System
open System.Diagnostics
open System.IO
open System.Text
open Composit.VsockWaylandTransport

let mutable private passed = 0
let mutable private failed = 0

let private check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let private checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

let private toHex (bytes: byte[]) : string =
    let sb = StringBuilder(bytes.Length * 2)
    for b in bytes do
        sb.Append(b.ToString("x2")) |> ignore
    sb.ToString()

let private fromHex (hex: string) : byte[] =
    let clean = hex.Trim()
    if clean.Length % 2 <> 0 then
        failwithf "odd hex length: %d" clean.Length
    let out = Array.zeroCreate<byte> (clean.Length / 2)
    for i = 0 to out.Length - 1 do
        out.[i] <- Convert.ToByte(clean.Substring(i * 2, 2), 16)
    out

let private framesEqual (a: Frame) (b: Frame) : bool =
    match a, b with
    | Wire x, Wire y -> x = y
    | ShmCreate (p1, s1), ShmCreate (p2, s2) -> p1 = p2 && s1 = s2
    | ShmData (p1, o1, d1), ShmData (p2, o2, d2) -> p1 = p2 && o1 = o2 && d1 = d2
    | ShmResize (p1, s1), ShmResize (p2, s2) -> p1 = p2 && s1 = s2
    | ShmClose p1, ShmClose p2 -> p1 = p2
    | _ -> false

let private runProc (fileName: string) (args: string list) (stdinText: string option) : int * string * string =
    let psi = ProcessStartInfo(fileName)
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.RedirectStandardInput <- stdinText.IsSome
    psi.UseShellExecute <- false
    for a in args do
        psi.ArgumentList.Add(a)
    use p = Process.Start(psi)
    match stdinText with
    | Some text ->
        p.StandardInput.Write(text)
        p.StandardInput.Close()
    | None -> ()
    let stdout = p.StandardOutput.ReadToEnd()
    let stderr = p.StandardError.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, stdout, stderr

let private cSource = """
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "rbt_vsock_proto.h"

static void emit_hex(const char *tag, const uint8_t *buf, size_t len) {
    printf("%s ", tag);
    for (size_t i = 0; i < len; ++i) {
        printf("%02x", buf[i]);
    }
    putchar('\n');
}

static int hex_val(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

static size_t parse_hex(const char *s, uint8_t *out, size_t cap) {
    size_t n = strlen(s);
    if (n % 2 != 0 || n / 2 > cap) return (size_t)-1;
    for (size_t i = 0; i < n / 2; ++i) {
        int hi = hex_val(s[i * 2]);
        int lo = hex_val(s[i * 2 + 1]);
        if (hi < 0 || lo < 0) return (size_t)-1;
        out[i] = (uint8_t)((hi << 4) | lo);
    }
    return n / 2;
}

static int do_emit(void) {
    uint8_t frame[256];
    rbt_wl_header_t hdr;

    /* 1. wire_empty */
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_WIRE, 0u, 0u };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    emit_hex("wire_empty", frame, RBT_WL_HEADER_SIZE);

    /* 2. wire_wl (typical wl_display.get_registry header + args) */
    const uint8_t wl_bytes[12] = { 0x01,0x00,0x00,0x00, 0x0c,0x00,0x01,0x00, 0x02,0x00,0x00,0x00 };
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_WIRE, 0u, sizeof(wl_bytes) };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    memcpy(frame + RBT_WL_HEADER_SIZE, wl_bytes, sizeof(wl_bytes));
    emit_hex("wire_wl", frame, RBT_WL_HEADER_SIZE + sizeof(wl_bytes));

    /* 3. shm_create_basic */
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_SHM_CREATE, 0u, RBT_WL_SHM_CREATE_SIZE };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    if (rbt_wl_encode_shm_create(frame + RBT_WL_HEADER_SIZE, 1u, 65536u) != RBT_PROTO_OK) return 1;
    emit_hex("shm_create_basic", frame, RBT_WL_HEADER_SIZE + RBT_WL_SHM_CREATE_SIZE);

    /* 4. shm_create_hi */
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_SHM_CREATE, 0u, RBT_WL_SHM_CREATE_SIZE };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    if (rbt_wl_encode_shm_create(frame + RBT_WL_HEADER_SIZE, 0xDEADBEEFu, 0x01020304u) != RBT_PROTO_OK) return 1;
    emit_hex("shm_create_hi", frame, RBT_WL_HEADER_SIZE + RBT_WL_SHM_CREATE_SIZE);

    /* 5. shm_data_empty */
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_SHM_DATA, 0u, RBT_WL_SHM_DATA_HDR_SIZE };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    if (rbt_wl_encode_shm_data_hdr(frame + RBT_WL_HEADER_SIZE, 7u, 4096u, 0u) != RBT_PROTO_OK) return 1;
    emit_hex("shm_data_empty", frame, RBT_WL_HEADER_SIZE + RBT_WL_SHM_DATA_HDR_SIZE);

    /* 6. shm_data_pattern */
    const uint8_t pat[8] = { 0x00, 0x11, 0x22, 0x7f, 0x80, 0xaa, 0xfe, 0xff };
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_SHM_DATA, 0u, RBT_WL_SHM_DATA_HDR_SIZE + sizeof(pat) };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    if (rbt_wl_encode_shm_data_hdr(frame + RBT_WL_HEADER_SIZE, 42u, 128u, sizeof(pat)) != RBT_PROTO_OK) return 1;
    memcpy(frame + RBT_WL_HEADER_SIZE + RBT_WL_SHM_DATA_HDR_SIZE, pat, sizeof(pat));
    emit_hex("shm_data_pattern", frame, RBT_WL_HEADER_SIZE + RBT_WL_SHM_DATA_HDR_SIZE + sizeof(pat));

    /* 7. shm_resize */
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_SHM_RESIZE, 0u, RBT_WL_SHM_RESIZE_SIZE };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    if (rbt_wl_encode_shm_resize(frame + RBT_WL_HEADER_SIZE, 42u, 131072u) != RBT_PROTO_OK) return 1;
    emit_hex("shm_resize", frame, RBT_WL_HEADER_SIZE + RBT_WL_SHM_RESIZE_SIZE);

    /* 8. shm_close */
    hdr = (rbt_wl_header_t){ RBT_WL_MAGIC, RBT_WL_FRAME_SHM_CLOSE, 0u, RBT_WL_SHM_CLOSE_SIZE };
    if (rbt_wl_encode_header(frame, &hdr) != RBT_PROTO_OK) return 1;
    if (rbt_wl_encode_shm_close(frame + RBT_WL_HEADER_SIZE, 42u) != RBT_PROTO_OK) return 1;
    emit_hex("shm_close", frame, RBT_WL_HEADER_SIZE + RBT_WL_SHM_CLOSE_SIZE);

    return 0;
}

static int do_decode(void) {
    char line[1024];
    uint8_t buf[512];
    while (fgets(line, sizeof(line), stdin)) {
        size_t len = strlen(line);
        while (len > 0 && (line[len - 1] == '\n' || line[len - 1] == '\r')) line[--len] = '\0';
        if (len == 0) continue;
        char *sp = strchr(line, ' ');
        if (!sp) return 2;
        *sp = '\0';
        const char *tag = line;
        size_t n = parse_hex(sp + 1, buf, sizeof(buf));
        if (n == (size_t)-1 || n < RBT_WL_HEADER_SIZE) {
            printf("ERR %s short\n", tag);
            continue;
        }
        rbt_wl_header_t hdr;
        int rc = rbt_wl_decode_header(buf, &hdr);
        if (rc != RBT_PROTO_OK) {
            printf("ERR %s hdr=%d\n", tag, rc);
            continue;
        }
        if (n != RBT_WL_HEADER_SIZE + (size_t)hdr.payload_len) {
            printf("ERR %s len_mismatch\n", tag);
            continue;
        }
        const uint8_t *pay = buf + RBT_WL_HEADER_SIZE;
        switch (hdr.frame_type) {
        case RBT_WL_FRAME_WIRE:
            printf("OK %s WIRE ", tag);
            for (uint32_t i = 0; i < hdr.payload_len; ++i) printf("%02x", pay[i]);
            putchar('\n');
            break;
        case RBT_WL_FRAME_SHM_CREATE: {
            uint32_t pid = 0, sz = 0;
            rc = rbt_wl_decode_shm_create(pay, hdr.payload_len, &pid, &sz);
            if (rc != RBT_PROTO_OK) printf("ERR %s shm_create=%d\n", tag, rc);
            else printf("OK %s SHM_CREATE %u %u\n", tag, pid, sz);
            break;
        }
        case RBT_WL_FRAME_SHM_DATA: {
            uint32_t pid = 0, off = 0, dlen = 0;
            rc = rbt_wl_decode_shm_data_hdr(pay, hdr.payload_len, &pid, &off, &dlen);
            if (rc != RBT_PROTO_OK) printf("ERR %s shm_data=%d\n", tag, rc);
            else {
                printf("OK %s SHM_DATA %u %u ", tag, pid, off);
                for (uint32_t i = 0; i < dlen; ++i) printf("%02x", pay[RBT_WL_SHM_DATA_HDR_SIZE + i]);
                putchar('\n');
            }
            break;
        }
        case RBT_WL_FRAME_SHM_RESIZE: {
            uint32_t pid = 0, nsz = 0;
            rc = rbt_wl_decode_shm_resize(pay, hdr.payload_len, &pid, &nsz);
            if (rc != RBT_PROTO_OK) printf("ERR %s shm_resize=%d\n", tag, rc);
            else printf("OK %s SHM_RESIZE %u %u\n", tag, pid, nsz);
            break;
        }
        case RBT_WL_FRAME_SHM_CLOSE: {
            uint32_t pid = 0;
            rc = rbt_wl_decode_shm_close(pay, hdr.payload_len, &pid);
            if (rc != RBT_PROTO_OK) printf("ERR %s shm_close=%d\n", tag, rc);
            else printf("OK %s SHM_CLOSE %u\n", tag, pid);
            break;
        }
        default:
            printf("ERR %s unknown_type\n", tag);
            break;
        }
    }
    return 0;
}

int main(int argc, char **argv) {
    if (argc == 2 && strcmp(argv[1], "emit") == 0) return do_emit();
    if (argc == 2 && strcmp(argv[1], "decode") == 0) return do_decode();
    fprintf(stderr, "usage: %s emit|decode\n", argv[0]);
    return 1;
}
"""

let private vectors : (string * Frame) list =
    [ "wire_empty",       Wire [||]
      "wire_wl",          Wire [| 0x01uy; 0x00uy; 0x00uy; 0x00uy; 0x0cuy; 0x00uy; 0x01uy; 0x00uy; 0x02uy; 0x00uy; 0x00uy; 0x00uy |]
      "shm_create_basic", ShmCreate (1u, 65536u)
      "shm_create_hi",    ShmCreate (0xDEADBEEFu, 0x01020304u)
      "shm_data_empty",   ShmData (7u, 4096u, [||])
      "shm_data_pattern", ShmData (42u, 128u, [| 0x00uy; 0x11uy; 0x22uy; 0x7fuy; 0x80uy; 0xaauy; 0xfeuy; 0xffuy |])
      "shm_resize",       ShmResize (42u, 131072u)
      "shm_close",        ShmClose 42u ]

let private expectedCDecoded (tag: string) (frame: Frame) : string =
    match frame with
    | Wire d -> sprintf "OK %s WIRE %s" tag (toHex d)
    | ShmCreate (p, s) -> sprintf "OK %s SHM_CREATE %u %u" tag p s
    | ShmData (p, o, d) -> sprintf "OK %s SHM_DATA %u %u %s" tag p o (toHex d)
    | ShmResize (p, s) -> sprintf "OK %s SHM_RESIZE %u %u" tag p s
    | ShmClose p -> sprintf "OK %s SHM_CLOSE %u" tag p

let private makeRawHeader (magic: uint32) (frameType: uint16) (flags: uint16) (payloadLen: uint32) (extra: byte[]) : byte[] =
    let out = Array.zeroCreate<byte> (HeaderSize + extra.Length)
    writeU32LE out 0 magic
    writeU16LE out 4 frameType
    writeU16LE out 6 flags
    writeU32LE out 8 payloadLen
    if extra.Length > 0 then Array.blit extra 0 out HeaderSize extra.Length
    out

let private repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let private guestDir = Path.Combine(repoRoot, "user", "linux-guest")
let private tempDir = Path.Combine(Path.GetTempPath(), "rbt_rwl1_interop_" + Guid.NewGuid().ToString("N"))

try
    Directory.CreateDirectory(tempDir) |> ignore
    let cFile = Path.Combine(tempDir, "interop.c")
    let binFile = Path.Combine(tempDir, "interop")
    File.WriteAllText(cFile, cSource)

    // Compile scratch C11 helper against user/linux-guest/rbt_vsock_proto.h
    let (ccRc, _ccOut, ccErr) =
        runProc "cc" [ "-std=c11"; "-O2"; "-Wall"; "-Wextra"; "-Werror"; "-pedantic"; "-I" + guestDir; cFile; "-o"; binFile ] None
    if ccRc <> 0 then
        failwithf "C compile failed (rc=%d): %s" ccRc ccErr
    check "C11 interop helper compiled cleanly (-Wall -Wextra -Werror -pedantic)" true

    // -------------------------------------------------------------------------
    // 1. C encoder -> F# decoder + exact byte-for-byte parity vs F# encoder
    // -------------------------------------------------------------------------
    let (emitRc, emitOut, emitErr) = runProc binFile [ "emit" ] None
    if emitRc <> 0 then
        failwithf "C emit failed (rc=%d): %s" emitRc emitErr
    let cVectors =
        emitOut.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.map (fun line ->
            let sp = line.IndexOf(' ')
            line.Substring(0, sp), line.Substring(sp + 1))
        |> Map.ofArray

    checkEq "C emitted vector count" cVectors.Count vectors.Length

    let streamAll = ResizeArray<byte>()
    let fsharpStdin = StringBuilder()

    for (tag, expectedFrame) in vectors do
        let cHex = Map.find tag cVectors
        let cBytes = fromHex cHex
        streamAll.AddRange(cBytes)

        // Exact byte-for-byte parity: C encoder == F# encoder
        match encodeFrame expectedFrame with
        | Error e -> failwithf "F# encodeFrame failed for %s: %A" tag e
        | Ok fsBytes ->
            checkEq (sprintf "byte parity C==F# (%s)" tag) (toHex fsBytes) cHex
            fsharpStdin.AppendLine(sprintf "%s %s" tag (toHex fsBytes)) |> ignore

        // C bytes -> F# decoder (whole frame)
        let dec = createDecoder ()
        match feed dec cBytes 0 cBytes.Length with
        | Error e ->
            failed <- failed + 1
            eprintfn "FAIL: F# decode of C %s failed: %A" tag e
        | Ok [ f ] ->
            check (sprintf "C->F# decoded frame matches (%s)" tag) (framesEqual f expectedFrame)
        | Ok other ->
            failed <- failed + 1
            eprintfn "FAIL: C->F# %s expected 1 frame, got %d" tag other.Length

    // -------------------------------------------------------------------------
    // 2. Streaming parity: all C frames coalesced AND fed 1 byte at a time
    // -------------------------------------------------------------------------
    let allBytes = streamAll.ToArray()
    let expectedFrames = vectors |> List.map snd

    let decBulk = createDecoder ()
    match feed decBulk allBytes 0 allBytes.Length with
    | Ok decoded ->
        checkEq "coalesced C->F# frame count" decoded.Length expectedFrames.Length
        if decoded.Length = expectedFrames.Length then
            List.iter2 (fun (tag, exp) act ->
                check (sprintf "coalesced C->F# matches (%s)" tag) (framesEqual act exp)) vectors decoded
    | Error e ->
        failed <- failed + 1
        eprintfn "FAIL: coalesced C->F# decode error: %A" e

    let decByte = createDecoder ()
    let streamed = ResizeArray<Frame>()
    let mutable byteOk = true
    for i = 0 to allBytes.Length - 1 do
        match feed decByte allBytes i 1 with
        | Ok fs -> streamed.AddRange(fs)
        | Error e ->
            byteOk <- false
            eprintfn "FAIL: 1-byte feed error at %d: %A" i e
    check "1-byte streaming C->F# no errors" byteOk
    checkEq "1-byte streaming C->F# frame count" streamed.Count expectedFrames.Length
    if streamed.Count = expectedFrames.Length then
        for i = 0 to expectedFrames.Length - 1 do
            let (tag, exp) = vectors.[i]
            check (sprintf "1-byte streaming C->F# matches (%s)" tag) (framesEqual streamed.[i] exp)

    // -------------------------------------------------------------------------
    // 3. F# encoder -> C decoder round-trip
    // -------------------------------------------------------------------------
    let (decRc, decOut, decErr) = runProc binFile [ "decode" ] (Some (fsharpStdin.ToString()))
    if decRc <> 0 then
        failwithf "C decode failed (rc=%d): %s" decRc decErr
    let cLines =
        decOut.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
    checkEq "F#->C decoded line count" cLines.Length vectors.Length
    if cLines.Length = vectors.Length then
        for i = 0 to vectors.Length - 1 do
            let (tag, frame) = vectors.[i]
            checkEq (sprintf "F#->C decode (%s)" tag) cLines.[i] (expectedCDecoded tag frame)

    // -------------------------------------------------------------------------
    // 4. Negative / rejection parity (both C and F# must reject)
    // -------------------------------------------------------------------------
    let badCases : (string * byte[]) list =
        [ "bad_magic",       makeRawHeader 0x52574C30u FrameWire 0us 0u [||]
          "bad_type_0",      makeRawHeader Magic 0us 0us 0u [||]
          "bad_type_6",      makeRawHeader Magic 6us 0us 0u [||]
          "nonzero_flags",   makeRawHeader Magic FrameWire 1us 0u [||]
          "too_large",       makeRawHeader Magic FrameWire 0us (uint32 (MaxPayloadBytes + 1)) [||]
          "create_short",    makeRawHeader Magic FrameShmCreate 0us 7u (Array.zeroCreate 7)
          "data_short",      makeRawHeader Magic FrameShmData 0us 11u (Array.zeroCreate 11)
          "resize_long",     makeRawHeader Magic FrameShmResize 0us 9u (Array.zeroCreate 9)
          "close_short",     makeRawHeader Magic FrameShmClose 0us 3u (Array.zeroCreate 3)
          "data_inner_len",  (let p = Array.zeroCreate<byte> 14
                              writeU32LE p 0 1u
                              writeU32LE p 4 0u
                              writeU32LE p 8 99u // mismatch vs 2 available bytes
                              makeRawHeader Magic FrameShmData 0us 14u p) ]

    let badStdin = StringBuilder()
    for (name, bytes) in badCases do
        badStdin.AppendLine(sprintf "%s %s" name (toHex bytes)) |> ignore
        let dec = createDecoder ()
        match feed dec bytes 0 bytes.Length with
        | Error _ -> check (sprintf "F# rejects %s" name) true
        | Ok frames ->
            failed <- failed + 1
            eprintfn "FAIL: F# unexpectedly accepted %s: %A" name frames

    let (badRc, badOut, badErr) = runProc binFile [ "decode" ] (Some (badStdin.ToString()))
    if badRc <> 0 then
        failwithf "C negative decode failed (rc=%d): %s" badRc badErr
    let badLines = badOut.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries)
    checkEq "C negative case line count" badLines.Length badCases.Length
    if badLines.Length = badCases.Length then
        for i = 0 to badCases.Length - 1 do
            let (name, _) = badCases.[i]
            check (sprintf "C rejects %s (got %s)" name badLines.[i]) (badLines.[i].StartsWith("ERR " + name + " "))
finally
    if Directory.Exists(tempDir) then
        try Directory.Delete(tempDir, true) with _ -> ()

if failed > 0 then
    eprintfn "FAIL: %d failed, %d passed" failed passed
    exit 1
else
    printfn "PASS: %d/%d checks passed (RWL1 C11 <-> F# byte-for-byte interop)" passed (passed + failed)
