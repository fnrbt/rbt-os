#load "../../rbt-compiler/stdlib/Text.fs"
#load "../../rbt-renderer/PixelRaster.fs"
#load "../../rbt-renderer/RectScene.fs"
#load "../os/app_canvas.fs"
#load "../user/apps/PdfScene.fs"
#load "../../rbt-wisp/pdfviewer/PdfNavigation.fs"
#load "../../rbt-wisp/pdfviewer/PdfPages.fs"
#load "../user/apps/PdfApp.fs"
#load "../../rbt-wisp/editor/Rope.fs"
#load "../../rbt-wisp/editor/Editing.fs"
#load "../../rbt-wisp/editor/KeyMap.fs"
#load "../user/apps/EditorHistory.fs"
#load "../user/apps/EditorApp.fs"
#load "../../rbt-image-edit/src/Rbt.ImageEdit.App/ImageEditCore.fs"
#load "../user/boxes/WasmDither.fs"
#load "../user/boxes/WasmMono.fs"
#load "../user/apps/ImageApp.fs"
#load "DocumentChecks.fs"

if DocumentChecks.main () <> 42 then failwith "document checks"
let packedPages () =
    use stream = System.IO.File.OpenRead(__SOURCE_DIRECTORY__ + "/../../rbt-wisp/pdfviewer/PdfPages.rbp")
    use reader = new System.IO.BinaryReader(stream)
    PdfPages.pages reader.ReadBytes
if not (DocumentChecks.pdf (packedPages ())) then failwith "packed PDF restoration"
printfn "PASS: editor replace/undo/search, image layer editing, PDF bookmark and scroll restoration"
