// dotnet fsi --define:RBO_HOST scripts/test_composit_scene.fsx
#load "compositor_fixture.fsx"
#load "../os/rbo.fs"
#load "../os/managed_link.fs"
#load "../services/graphics/composit_image.fs"
#load "../lib/protocols/SceneClient.fs"

open SceneClient
module WM = CompositImage

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let scene () =
    let s = CompositDispatch.create CompositWire.capacity
    check "scene ABI" CompositWire.sceneAbi (s (CompositWire.request CompositWire.SceneVersion 0 0))
    s

let cover desktop slot x y r b =
    project desktop slot x y (r-x) (b-y) (r-x) (b-y) DrawWire.Opaque

let root, child, nested = scene (), scene (), scene ()
for s in [root; child; nested] do
    WM.map s 0
    WM.map s 7
    WM.map s 2
    WM.focus s 2 |> ignore

let motion word = child word |> ignore
motion (SeatWire.request SeatWire.Sources 0 1)
motion (SeatWire.screen 800 600)
cover child 0 300 200 500 400
let plan desktop action mode x y w h =
    planWindow desktop action 0 mode (CompositWire.Desktop ||| CompositWire.Framed) w h (struct (x,y,w,h)) 0 0
let restore desktop = plan desktop CompositWire.SnapRestore 2 10 20 780 570
let noHistory = struct (CompositWire.EndDrag, 10, 20, 780, 570)
check "maximize child" (struct (CompositWire.EndDrag ||| 2, 10, 20, 780, 570))
    (plan child CompositWire.SnapMaximize 0 10 20 780 570)
beginDrag child 0 5u true
motion (SeatWire.request SeatWire.RelativeX 0 -400)
motion (SeatWire.request SeatWire.RelativeY 0 -300)
motion (SeatWire.request SeatWire.Apply 0 0)
check "anchored to work area" (struct (10, 20, 490, 380)) (drag child 10 20 780 570)
check "parent has no child restore" noHistory (restore root)
check "saved window" (struct (CompositWire.EndDrag, 300, 200, 200, 200)) (restore child)
WM.raiseWindow child 0
check "raise without refocus" 2 (WM.focused child)
check "child hit" 0 (pick child 0x85)
check "parent hit" 2 (pick root 0x85)
check "intersection behind front" 7 (pick child 0x80)
check "no mapped intersection" -1 (pick child 0x02)
check "hide front" 0x83L (order child 1)
cover child 2 -10 7 80 50
check "middle opaque" 0x31L (paint child 0 0 0 7 80 50)
check "exposed strip" 0x100000831L (paint child 0 0 0 7 81 50)
cover child 0 0 0 200 200
check "hidden cover ignored" 0x100000083L (paint child 1 0 0 0 100 100)
check "all hidden" 0x100000000L (paint child 0xff 0 0 0 80 50)

WM.moveToWorkspace nested 2 1
cover nested 2 0 0 1 1
check "workspace cover ignored" 0x100000018L (paint nested 0 0 0 0 1 1)
check "workspace hit" 7 (pick nested 0xff)
check "focus survivor" 0 (WM.replacement nested 7 0xff)
check "switch nested" true (WM.selectWorkspace nested 1)
check "clear focus" true (WM.focus nested -1)
check "nested workspace" 3L (order nested 0)
check "parent workspace" 0x183L (order root 0)
check "parent focus" 2 (WM.focused root)
check "child stack" 0x831L (order child 0)
WM.remove child 0
check "removed hit" -1 (pick child 1)
WM.map child 0
check "no stale restore" noHistory (restore child)
check "recycled slot does not occlude" 0x100000831L (paint child 0 0 0 0 1 1)
for sid = 7 downto 0 do WM.map root sid
check "full stack" 0x87654321L (order root 0)
check "background over eighth slot" 0x187654321L (paint root 0 0 0 0 1 1)
cover root 7 0 0 1 1
check "eighth slot opaque" 0x87654321L (paint root 0 0 0 0 1 1)

beginFrame root
beginFrame child
request child
finishFrame child
finishFrame root
check "root idle" false (pending root)
check "in-flight damage" true (pending child)
beginFrame child
finishFrame child
check "child idle" false (pending child)
check "nested still due" true (pending nested)

check "snap shortcut" (Snap Right) (shortcut child 106 false)
check "restore shortcut" (Snap Restore) (shortcut child 108 false)
check "move shortcut" (Workspace (3, true)) (shortcut nested 5 true)
check "switch shortcut" (Workspace (0, false)) (shortcut root 2 false)
check "unknown shortcut" Unbound (shortcut root 6 true)
check "right odd" (struct (2, -51, -4, 51, 77)) (plan child CompositWire.SnapRight 0 -101 -4 101 77)
check "bottom odd" (struct (2, -9, -39, 101, 39)) (plan nested CompositWire.SnapBottom 0 -9 -77 101 77)
check "full signed bounds" (struct (CompositWire.EndDrag ||| 2, -90000, -80000, 90001, 80003))
    (plan root CompositWire.SnapMaximize 0 -90000 -80000 90001 80003)
check "large offset" (struct (2, -1, -1, 70001, 24)) (plan child CompositWire.SnapRight 0 -70001 -1 140001 24)
check "cannot tile below minimum height" (struct (-1, 0, 0, 0, 0)) (plan child CompositWire.SnapRight 0 -70001 -1 140001 3)
printfn "compositor recursive scene PASS"
