"""HOME_DESKTOP=1: exercise native clients alongside both NT editors and Xorg."""
import os
from composit_qmp import CARET, EDITOR, LIGHTS, active
from engine_screen import close_point
from engine_windows import INK, same_ink
from home_lifetime import HomePanel, editor_ink
from render_probe_qmp import lights


HOME = (8, 292)
DINAH = (1480, 706)
BROWSER = (1480, 872)


def dinah(image, enabled):
    x, y = DINAH
    strip = (92, 154, 232) if enabled else (82, 97, 116)
    # Inside the mark of the normal client's 1x checkbox and of the timer's 2x one.
    marks = {image.getpixel((x + 32, y + 68)), image.getpixel((x + 34, y + 68))}
    return (image.getpixel((x + 104, y + 3)) == strip
            and ((248, 250, 253) in marks if enabled else marks == {(44, 46, 52)}))


def browser(image, moved):
    x, y = BROWSER
    bg = (20, 35, 56)
    left, right = (bg, (255, 144, 72)) if moved else ((57, 213, 176), bg)
    return (image.getpixel((x + 80, y + 100)) == left and image.getpixel((x + 160, y + 100)) == bg
            and image.getpixel((x + 240, y + 100)) == right)


def live_browser(ui, launch, logged):
    from browser_live import Browser, INITIAL, LEFT, PAPER, page_top
    from browser_live_site import notebook

    x, y = HOME
    with notebook() as server:
        launch('Browser', 'browser', 'home-browser-menu', b'[WEB] chrome ready\n')
        ui.witness('browser-chrome', lambda im:
                   any(active(im, (x + LEFT, y + row)) for row in range(150, 210)))
        ui.chord('ctrl', 'l')
        ui.chord('ctrl', 'a')
        for letter in 'http://host.test/':
            if letter == ':':
                ui.chord('shift', 'semicolon')
            else:
                ui.key({'/': 'slash', '.': 'dot'}.get(letter, letter))
            ui.pause(.05)
        start = len(ui.log)
        ui.key('ret')
        logged(start, b'[WEB] page ready\n')
        top = y + ui.witness('browser-notebook', lambda im:
                             page_top(im.crop((x, y, x + 1024, y + 768))), 25)
        if not server.files.keys() <= server.paths:
            raise RuntimeError(f'missing notebook resources: {server.files.keys() - server.paths}')

    # Slide the live client to Home's right edge. This uncovers all three
    # Lights samples while keeping the DOM control left of the Xorg surface.
    left = x + 1024 - 800 - 5
    origin = (left, top - 62)
    ui.move((x + LEFT + 140, origin[1] - 11))
    ui.button(True)
    ui.move((left + 140, origin[1] - 11))
    ui.button(False)
    arranged = ui.witness('browser-arranged', lambda im: active(im, origin)
                          and im.getpixel((left + 8, top + 300)) == PAPER
                          and im.getpixel((x + LEFT + 8, top + 300)) != PAPER and im)

    def note(im, scrolled=True):
        return (im.getpixel((left + 135, top + 176)) == (PAPER if scrolled else INITIAL)
                and im.getpixel((left + 135, top + 90)) == (INITIAL if scrolled else PAPER))

    ui.move((left + 100, top + 160))
    Browser.wheel(ui, 'down')
    ui.witness('browser-scrolled', note, 15)
    return origin, note, arranged


def exercise_home(ui, texts):
    def logged(start, *markers):
        for marker in markers:
            ui.until(marker.decode().strip(), lambda: ui.log.find(marker, start) >= 0, 20)

    def focus(name, origin, offset=140):
        x, y = origin
        ui.click((x + offset, y - 11))
        ui.witness(name + '-focused', lambda im: active(im, origin), 15)

    live = os.getenv('BROWSER_LIVE') == '1'
    logged(0, b'[HOME] ready 1024 768\n', b'[WISP] configured\n')
    if not live:
        logged(0, b'[WEB] ready\n')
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

    ui.witness('home-ready', lambda im: panel(im) and (live or browser(im, False)) and dinah(im, False), 15)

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

    if live:
        origin, played, arranged = live_browser(ui, launch, logged)
        # The active browser's shadow reaches both siblings. Preserve the
        # glyph mask and all shaded tile pixels through DOM and focus changes,
        # then require their original unshadowed pixels again after close.
        tiles = (cx - 60, cy - 60, cx + 10, cy + 10)
        shaded = arranged.crop(tiles)
        if editor_ink(arranged, suffix) != editor_ink(edited, (0, 0, *edited.size)):
            raise RuntimeError('browser obscured the edited text')
        shaded_text = arranged.crop(suffix)
    else:
        def played(im):
            return browser(im, True)

        focus('browser', BROWSER)
        ui.key('spc')
        # Clear the active frame's long shadow before sampling nearby Dinah.
        ui.witness('browser-played', played, 20)
        focus('home-after-browser', HOME, -2)
    ui.witness('browser-toggle', lambda im: played(im) and dinah(im, False))
    focus('dinah', DINAH)
    ui.key('spc')
    ui.witness('dinah-played', lambda im: dinah(im, True))
    focus('home-after-dinah', HOME, -2)
    ui.witness('dinah-toggle', lambda im: played(im) and dinah(im, True))

    originals = [text.point(INK) for text in texts]

    def siblings(im, shadow=False):
        if shadow:
            native = im.crop(suffix) == shaded_text and im.crop(tiles) == shaded
        else:
            native = im.crop(suffix) == edited and lights(im, True, cx, cy)
        return (panel(im) and native and dinah(im, True)
                and all(same_ink(ui.editor_text(im, i).point(INK), ink) for i, ink in enumerate(originals)))

    ui.linux_scanout('integrated', lambda im: siblings(im, live) and played(im))
    if live:
        from browser_live import Browser
        focus('home-after-linux', HOME, -2)
        focus('browser-return', origin)
        ui.move((origin[0] + 100, origin[1] + 222))
        Browser.wheel(ui, 'up')
        ui.witness('browser-reopened-note', lambda im: played(im, False), 15)
        start = len(ui.log)
        ui.click(close_point(origin))
        logged(start, b'[WEB] closed\n')
        ui.linux_scanout('integrated-after-browser', lambda im: siblings(im) and not played(im, False))

    clients = set()

    def closed(name, start, *markers):
        logged(start, *markers)
        clients.add(ui.client_release(name, start)[1])

    # Close the parent, not its children. Both apps must release their own
    # frames and the launcher must finish waiting for the subtree.
    start = len(ui.log)
    ui.click(close_point(HOME))
    closed('Home', start, b'[APPS] closed 2\n', b'[APPS] closed 3\n', b'[HOME] subtree retired\n')
    ui.witness('home-closed', lambda im: not panel(im) and (live or played(im)) and dinah(im, True))
    if not live:
        focus('browser-return', BROWSER)
        start = len(ui.log)
        ui.key('esc')
        closed('browser', start, b'[WEB] closed\n')
        ui.witness('browser-closed', lambda im: not played(im) and dinah(im, True))
    focus('dinah-return', DINAH)
    start = len(ui.log)
    ui.key('esc')
    closed('Dinah', start, b'[DINAH] exit=0\n')
    ui.witness('dinah-closed', lambda im: not dinah(im, True))
    # A live Browser is a child of Home, not a third outer GPU client.
    if len(clients) != (2 if live else 3):
        raise RuntimeError('missing distinct outer GPU client releases')
    print('Home editor and Wasm Lights, browser and Dinah responded and retired alongside NT and Linux', flush=True)
