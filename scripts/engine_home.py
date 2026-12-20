"""HOME_DESKTOP=1: exercise native clients alongside both NT editors and Xorg."""
import os
from composit_qmp import CARET, EDITOR, LIGHTS, active
from engine_screen import close_point
from engine_windows import INK, same_ink
from home_lifetime import HomePanel
from render_probe_qmp import lights


HOME = (8, 292)
DINAH = (1480, 706)
BROWSER = (1480, 872)


def dinah(image, enabled):
    x, y = DINAH
    strip, check = ((92, 154, 232), (248, 250, 253)) if enabled else ((82, 97, 116), (44, 46, 52))
    return image.getpixel((x + 104, y + 3)) == strip and image.getpixel((x + 32, y + 68)) == check


def browser(image, moved):
    x, y = BROWSER
    bg = (20, 35, 56)
    left, right = (bg, (255, 144, 72)) if moved else ((57, 213, 176), bg)
    return (image.getpixel((x + 80, y + 100)) == left and image.getpixel((x + 160, y + 100)) == bg
            and image.getpixel((x + 240, y + 100)) == right)


def exercise_home(ui, texts):
    def logged(start, *markers):
        for marker in markers:
            ui.until(marker.decode().strip(), lambda: ui.log.find(marker, start) >= 0, 20)

    def focus(name, origin, offset=140):
        x, y = origin
        ui.click((x + offset, y - 11))
        ui.witness(name + '-focused', lambda im: active(im, origin), 15)

    logged(0, b'[HOME] ready 1024 768\n', b'[WEB] ready\n', b'[WISP] configured\n')
    if os.environ.get('BROWSER_IMAGE'):
        logged(0, b'[WEB] native engine ready\n')
    # Lift Dinah out of the NT shadow first. The exposed part of Home's
    # title is now its close button, so raise via the left bevel instead.
    focus('dinah-initial', DINAH)
    focus('home', HOME, -2)
    x, y = HOME
    def panel(im):
        # Sample beyond the task buttons, which grow as clients map.
        return HomePanel.panel(im, HOME) and im.getpixel((x + 420, y + 10)) == (192, 192, 192)

    ui.witness('home-ready', lambda im: panel(im) and browser(im, False) and dinah(im, False), 15)

    def launch(title, query, witness, ready):
        ui.chord('meta_l', 'e')
        ui.witness(witness, lambda im: HomePanel.menu(im, HOME))
        start = len(ui.log)
        ui.type_text(query)
        ui.key('ret')
        logged(start, f'[HOME] launch {title}\n'.encode(), ready)

    inner = (x + 256, y + 192)
    launch('Home', 'home', 'outer-menu', b'[HOME] ready 720 512\n')
    ui.witness('inner-home', lambda im: active(im, inner) and HomePanel.panel(im, inner))
    start = len(ui.log)
    ui.click(close_point(inner))
    logged(start, b'[HOME] subtree retired\n')

    editor = (x + EDITOR[0], y + EDITOR[1])
    lights_origin = (x + LIGHTS[0], y + LIGHTS[1])
    launch('F# editor', 'f', 'home-menu-2', b'[APPS] ready 2 480 320\n')
    # Exclude both caret positions: insertion must shift actual text.
    suffix = (x + 90, y + 128, x + 136, y + 144)
    before = ui.witness('home-editor', lambda im: active(im, editor)
                        and im.getpixel((x + 80, y + 128)) == CARET and im.crop(suffix))
    ui.key('a')
    edited = ui.witness('home-edited', lambda im: im.getpixel((x + 88, y + 128)) == CARET
                        and (text := im.crop(suffix)) != before and text)

    launch('Wasm Lights', 'w', 'home-menu-3', b'[APPS] ready 3 480 320\n')
    cx = lights_origin[0] + 145
    ui.witness('home-lights', lambda im: active(im, lights_origin)
               and lights(im, False, cx, lights_origin[1] + 160))
    # Stack Lights below the editor, leaving the entire Linux surface to
    # their right when the Linux title is raised for the full Xorg digest.
    ui.move((x + 240, lights_origin[1] - 11))
    ui.button(True)
    ui.move((x + 240, y + 440 - 11))
    ui.button(False)
    cy = y + 440 + 160
    ui.witness('home-arranged', lambda im: active(im, (lights_origin[0], y + 440))
               and lights(im, False, cx, cy) and im.crop(suffix) == edited, 15)
    ui.key('spc')
    ui.witness('home-played', lambda im: lights(im, True, cx, cy) and im.crop(suffix) == edited)

    focus('browser', BROWSER)
    ui.key('spc')
    # The active frame's long shadow reaches the neighbouring client.
    # Check the live response, then compare both exact palettes together
    # after raising a distant window, with neither short shadow in the samples.
    ui.witness('browser-played', lambda im: browser(im, True), 20)
    focus('home-after-browser', HOME, -2)
    ui.witness('browser-toggle', lambda im: browser(im, True) and dinah(im, False))
    focus('dinah', DINAH)
    ui.key('spc')
    ui.witness('dinah-played', lambda im: dinah(im, True))
    focus('home-after-dinah', HOME, -2)
    ui.witness('dinah-toggle', lambda im: browser(im, True) and dinah(im, True))

    originals = [text.point(INK) for text in texts]
    ui.linux_scanout('integrated', lambda im:
                     panel(im) and im.crop(suffix) == edited and lights(im, True, cx, cy)
                     and browser(im, True) and dinah(im, True)
                     and all(same_ink(ui.editor_text(im, i).point(INK), ink) for i, ink in enumerate(originals)))

    clients = set()

    def closed(name, start, *markers):
        logged(start, *markers)
        clients.add(ui.client_release(name, start)[1])

    # Close the parent, not its children. Both apps must release their own
    # frames and the launcher must finish waiting for the subtree.
    start = len(ui.log)
    ui.click(close_point(HOME))
    closed('Home', start, b'[APPS] closed 2\n', b'[APPS] closed 3\n', b'[HOME] subtree retired\n')
    ui.witness('home-closed', lambda im: not panel(im) and browser(im, True) and dinah(im, True))
    focus('browser-return', BROWSER)
    start = len(ui.log)
    ui.key('esc')
    closed('browser', start, b'[WEB] closed\n')
    ui.witness('browser-closed', lambda im: not browser(im, True) and dinah(im, True))
    focus('dinah-return', DINAH)
    start = len(ui.log)
    ui.key('esc')
    closed('Dinah', start, b'[DINAH] exit=0\n')
    ui.witness('dinah-closed', lambda im: not dinah(im, True))
    if len(clients) != 3:
        raise RuntimeError('missing distinct Home, browser and Dinah GPU releases')
    print('Home editor and Wasm Lights, browser and Dinah responded and retired alongside NT and Linux', flush=True)
