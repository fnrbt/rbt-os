#load "../../rbt-compiler/stdlib/Text.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/RectScene.fs"
#load "../os/app_canvas.fs"
#load "../os/pdf_scene.fs"
#load "../../rbt-wisp/pdfviewer/PdfNavigation.fs"
#load "../../rbt-wisp/pdfviewer/PdfPages.fs"
#load "../os/pdf_app.fs"
#load "../../rbt-wisp/editor/Rope.fs"
#load "../../rbt-wisp/editor/Editing.fs"
#load "../../rbt-wisp/editor/KeyMap.fs"
#load "../os/editor_history.fs"
#load "../os/editor_app.fs"
#load "../../rbt-image-edit/src/Rbt.ImageEdit.App/ImageEditCore.fs"
#load "../user/boxes/WasmDither.fs"
#load "../user/boxes/WasmMono.fs"
#load "../os/image_app.fs"
#load "DocumentChecks.fs"

if DocumentChecks.main () <> 42 then failwith "document checks"
let packedPages () =
    use stream = System.IO.File.OpenRead(__SOURCE_DIRECTORY__ + "/../../rbt-wisp/pdfviewer/PdfPages.rbp")
    use reader = new System.IO.BinaryReader(stream)
    PdfPages.pages reader.ReadBytes
if not (DocumentChecks.pdf (packedPages ())) then failwith "packed PDF restoration"
printfn "PASS: editor replace/undo/search, image layer editing, PDF bookmark and scroll restoration"
