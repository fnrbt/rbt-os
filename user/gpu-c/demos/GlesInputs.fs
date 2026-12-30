/// Packs the inputs of gles_3d_demo.c for the F# client, so the C file stays their only source.
/// GlesBuild.sh runs it: reads $GLESSDK_SOURCE, writes $GLESSDK_TMP/inputs.bin.
/// Accepts only the literal forms used by that file; anything else is an error.
module GlesInputs

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.RegularExpressions

let require condition message = if not condition then failwith message

let absolutePath name =
    let value = Environment.GetEnvironmentVariable name
    require (not (String.IsNullOrEmpty value) && Path.IsPathFullyQualified value) $"{name} must be an absolute path"
    value

/// The initializer between a declaration that starts exactly one line and its ';'.
let initializer (source: string) (declaration: string) (body: string) : string =
    let pattern = @"^[ \t]*" + Regex.Escape declaration + @"\s*(" + body + @");[ \t]*\r?$"
    let found = Regex.Matches(source, pattern, RegexOptions.Multiline ||| RegexOptions.Singleline)
    require (found.Count = 1) $"expected exactly one supported '{declaration}', found {found.Count}"
    found[0].Groups[1].Value

let shader (source: string) (name: string) : string =
    // Printable ASCII; \n is the only escape.
    let line = @"\x22((?:[ !#-\[\]-~]|\\n)*)\x22"
    let body = initializer source $"static const char *{name} =" (@"(?:" + line + @"\s*)+")
    Regex.Matches(body, line)
    |> Seq.map (fun (m: Match) ->m.Groups[1].Value.Replace(@"\n", "\n"))
    |> String.concat ""

let floatItem = @"-?[0-9]+\.[0-9]+f"
let uintItem = @"(?:0|[1-9][0-9]{0,8})"
let braced item = @"\{\s*" + item + @"(?:\s*,\s*" + item + @")*\s*,?\s*\}"

/// A whole braced initializer of the given shape, without its block comments.
let braces source declaration shape : string =
    let raw = initializer source declaration @"(?>/\*.*?\*/|[^;/])+"
    let text = Regex.Replace(raw, @"/\*.*?\*/", " ", RegexOptions.Singleline).Trim()
    require (Regex.IsMatch(text, @"\A" + shape + @"\z")) $"unsupported initializer: {declaration}"
    text

let items name count item (text: string) : string[] =
    let found = [| for m in Regex.Matches(text, item) -> m.Value |]
    require (found.Length = count) $"{name}: expected {count} elements, found {found.Length}"
    found

let float32s name count text : float32[] =
    let style = NumberStyles.AllowLeadingSign ||| NumberStyles.AllowDecimalPoint
    items name count floatItem text
    |> Array.map (fun item ->
        let value = Single.Parse(item.TrimEnd('f'), style, CultureInfo.InvariantCulture)
        require (Single.IsFinite value) $"{name}: {item} is out of range"
        value)

let uints name count limit text : int[] =
    items name count uintItem text
    |> Array.map (fun item ->
        let value = Int32.Parse(item, NumberStyles.None, CultureInfo.InvariantCulture)
        require (value <= limit) $"{name}: {item} is out of range"
        value)

let pack (source: string) : byte[] =
    let array declaration item = braces source declaration (braced item)
    let vertices =
        array "static const vert_t g_verts[6] =" (braced floatItem)
        |> items "g_verts" 6 (braced floatItem)
        |> Array.collect (float32s "g_verts row" 8)
    let indices = array "static const uint16_t g_indices[6] =" uintItem |> uints "g_indices" 6 5
    let mvp = array "static const float g_mvp[16] =" floatItem |> float32s "g_mvp" 16
    let colors = array "const uint8_t colors[] =" uintItem |> uints "colors" 8 255

    let blob = Array.zeroCreate<byte> 856
    use writer = new BinaryWriter(new MemoryStream(blob)) // little-endian
    let seek (offset: int) = writer.Seek(offset, SeekOrigin.Begin) |> ignore
    let cstring (offset: int) size (value: string) =
        require (value.Length > 0 && value.Length < size) $"string at +{offset} does not fit {size} bytes"
        Encoding.ASCII.GetBytes(value).CopyTo(blob, offset)

    cstring 0 256 (shader source "g_vs_src")
    cstring 256 256 (shader source "g_fs_src")
    [ "aPos"; "aCol"; "uMvp"; "uTint" ] |> List.iteri (fun i name -> cstring (512 + 8 * i) 8 name)
    seek 544
    for value in vertices do writer.Write(value: float32)
    seek 736
    for value in indices do writer.Write(uint16 value)
    seek 752
    for value in mvp do writer.Write(value: float32)
    seek 816
    for value in colors do writer.Write(byte value)
    cstring 824 16 "[GLES-3D] PASS\n"
    cstring 840 16 "[GLES-3D] FAIL\n"
    blob

do
    try
        let source = File.ReadAllText(absolutePath "GLESSDK_SOURCE", UTF8Encoding(false, true))
        let output = Path.Combine(absolutePath "GLESSDK_TMP", "inputs.bin")
        let blob = pack source
        use file = new FileStream(output, FileMode.CreateNew, FileAccess.Write)
        file.Write(blob, 0, blob.Length)
    with error ->
        eprintfn "GlesInputs: %s" error.Message
        exit 1
