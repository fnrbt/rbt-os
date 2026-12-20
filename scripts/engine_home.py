"""HOME_DESKTOP=1: exercise native clients alongside both NT editors and Xorg."""
from engine_screen import FOCUSED
from engine_windows import INK, same_ink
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
        ui.witness(name + '-focused', lambda im: im.getpixel((x + 220, y - 11)) == FOCUSED)

    logged(0, b'[HOME] ready 1024 768\n', b'[WEB] ready\n', b'[WISP] configured\n')
    # The left NT frame begins at x=20. Raise Home via its exposed title,
    # without sending an extra click to the nested desktop or the editor.
    focus('home', HOME, 5)
    x, y = HOME

    def panel(im):
        return (im.getpixel((x + 240, y + 10)) == (192, 192, 192)
                and im.getpixel((x + 240, y + 34)) == (38, 75, 135))

    ui.witness('home-ready', lambda im: panel(im) and browser(im, False) and dinah(im, False), 15)

    def launch(title, row, index):
        ui.click((x + 32, y + 18))
        ui.witness(f'home-menu-{index}', lambda im: im.getpixel((x + 240, y + 52)) == (255, 255, 255)
                   and im.getpixel((x + 240, y + 90)) == (55, 107, 185))
        start = len(ui.log)
        ui.click((x + 96, y + row))
        ui.move((x + 540, y + 60))
        logged(start, f'[HOME] launch {title}\n'.encode(), f'[APPS] ready {index} 480 320\n'.encode())

    ui.click((x + 32, y + 18))
    ui.witness('outer-menu', lambda im: im.getpixel((x + 240, y + 52)) == (255, 255, 255))
    start = len(ui.log)
    ui.click((x + 96, y + 174))
    logged(start, b'[HOME] ready 720 512\n')
    ui.witness('inner-home', lambda im: im.getpixel((x + 496, y + 226)) == (38, 75, 135))
    ui.click((x + 966, y + 181))
    logged(start, b'[HOME] subtree retired\n')

    launch('F# editor', 90, 2)
    caret = (122, 172, 250)
    # Exclude both caret positions: insertion must shift actual text.
    suffix = (x + 90, y + 128, x + 136, y + 144)
    before = ui.witness('home-editor', lambda im: im.getpixel((x + 80, y + 128)) == caret and im.crop(suffix))
    ui.key('a')
    edited = ui.witness('home-edited', lambda im: im.getpixel((x + 88, y + 128)) == caret
                        and (text := im.crop(suffix)) != before and text)

    launch('Wasm Lights', 118, 3)
    cx = x + 48 + 145
    ui.witness('home-lights', lambda im: lights(im, False, cx, y + 112 + 160))
    # Stack Lights below the editor, leaving the entire Linux surface to
    # their right when the Linux title is raised for the full Xorg digest.
    ui.move((x + 240, y + 112 - 11))
    ui.button(True)
    ui.move((x + 240, y + 440 - 11))
    ui.button(False)
    cy = y + 440 + 160
    ui.witness('home-arranged', lambda im: lights(im, False, cx, cy) and im.crop(suffix) == edited)
    ui.key('spc')
    ui.witness('home-played', lambda im: lights(im, True, cx, cy) and im.crop(suffix) == edited)

    focus('browser', BROWSER)
    ui.key('spc')
    ui.witness('browser-toggle', lambda im: browser(im, True) and dinah(im, False), 20)
    focus('dinah', DINAH)
    ui.key('spc')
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
    ui.click((x + 1024 - 9, y - 11))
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
