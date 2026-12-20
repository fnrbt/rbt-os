"""Home interactions shared by the QMP probes; origins are client coordinates."""


def editor_ink(image, box):
    # A focused Motif frame casts a shadow over part of the sibling editor.
    # Compare all glyph and caret pixels, not the illumination of the paper.
    return image.crop(box).getchannel("B").point(lambda b: 255 if b > 110 else 0)


class HomePanel:
    def __init__(self, witness, drag, go, key):
        self.witness, self.drag, self.go, self.key = witness, drag, go, key

    @staticmethod
    def panel(im, origin=(0, 0)):
        x, y = origin
        return (im.getpixel((x + 240, y + 34)) == (38, 75, 135)
                and im.getpixel((x + 240, y + 35)) == (104, 160, 230))

    def desktop(self):
        return self.witness("desktop", lambda im: self.panel(im)
                            and im.getpixel((240, 10)) == (192, 192, 192)
                            and im.getpixel((240, 52)) == (15, 15, 17))

    @staticmethod
    def menu(im, origin=(0, 0), height=768):
        # Render.syncGeometry moves the 440px popup up on the smallest Home.
        x, y = origin
        y += min(36, max(0, height - 440))
        return (im.getpixel((x + 240, y + 16)) == (255, 255, 255)
                and im.getpixel((x + 240, y + 48)) == (192, 192, 192)
                and im.crop((x + 8, y + 36, x + 144, y + 52)).getchannel("R").getextrema()[0] < 128)

    def open(self, name, origin=(0, 0), height=768, shortcut=False):
        if shortcut:
            self.key("meta_l", "e")
        else:
            # Click the target desktop's own Apps button, not the outer Super+E.
            self.drag(origin[0] + 32, origin[1] + 18)
        return self.witness(name, lambda im: self.menu(im, origin, height))

    def choose(self, name, query="", origin=(0, 0), height=768):
        menu = self.open(name, origin, height)
        if query:
            # Filter first: long catalogs scroll and may have optional entries.
            for letter in query:
                self.key(letter)
            self.key("ret")
        else:
            # Exercise pointer activation and the installation's catalog order.
            self.drag(origin[0] + 96, origin[1] + 104)
        self.go(origin[0] + 260, origin[1] + 40)
        return menu

    def close(self, origin):
        # Motif's close box is on the left of the title, above client (0,0).
        self.drag(origin[0] + 9, origin[1] - 11)


def exercise(witness, drag, go, key, logged, mode):
    restore = mode == "home-life-restore"
    caret = (122, 172, 250)
    outer = (0, 0)
    nested = (256, 192)
    # The Motif frame reserves 5 pixels on the right and bottom.
    deep = (256 + 720 - 680 - 5, 192 + 512 - 432 - 5)
    ui = HomePanel(witness, drag, go, key)

    def choose(name, origin, query):
        x, y = origin
        menu = ui.choose(name, query, origin)
        # Fifth Wisp row: "Clone editor (fresh)" or the installed private editor.
        return menu.crop((x + 16, y + 204, x + 184, y + 232))

    ui.desktop()
    unbound = choose("outer-menu", outer, "")
    logged(b"[APPS] ready 2 480 320")
    if restore:
        logged(b"[APPS] restored 2")
    else:
        witness("outer-fresh", lambda im: im.getpixel((80, 128)) == caret)
        # Prefix with 'B ' so 'module Scratch' retains its syntax highlighting.
        key("shift", "b")
        key("spc")
        logged(b"[APPS] saved 2", count=2)

    # A restored document starts with its caret at column zero. Skip the two
    # caret pixels when comparing the sample with the clone on either boot.
    parent = witness("outer-document", lambda im: im.getpixel((80 if restore else 96, 128)) == caret)
    text = (80, 128, 208, 144)
    document = parent.crop(text)
    ink = editor_ink(parent, text)
    sample = parent.crop((98, 128, 208, 144))
    suffix = parent.crop((106, 128, 208, 144))  # Exclude both caret positions after typing.
    covered = (256, 192, 976, 704)
    underneath = parent.crop(covered)
    clone_text = (498, 400, 608, 416)  # (256,192) + (192,176) + editor inset (48,32) + 2px.

    rounds = 4 if restore else 1
    for n in range(1, rounds + 1):
        if choose(f"home-menu-{n}", outer, "home") != unbound:
            raise RuntimeError("nested clone changed the outer Home catalog")
        witness(f"nested-{n}", lambda im: ui.panel(im, nested))
        logged(b"[HOME] ready 720 512", count=n)
        if not restore:
            if choose("clone-menu", nested, "clone") != unbound:
                raise RuntimeError("nested editor already cloned on first boot")
            logged(b"[HOME] binding 4 1")
        if choose(f"private-menu-{n}", nested, "priv") == unbound:
            raise RuntimeError("missing private editor in nested catalog")
        logged(b"[HOME] launch F# editor (private)", count=n)
        logged(b"[APPS] ready 2 480 320", count=n + 1)
        fresh = witness(f"private-fresh-{n}", lambda im: im.getpixel((496, 400)) == caret
                        and im.crop(clone_text) == sample and editor_ink(im, text) == ink)
        shaded = fresh.crop(text)
        key("shift", "a")
        witness(f"private-edit-{n}", lambda im: im.getpixel((504, 400)) == caret
                and im.crop((506, 400, 608, 416)) != suffix and im.crop(text) == shaded)

        quota = restore and n == rounds
        if quota:
            ui.choose("depth-menu", "home", nested)
            logged(b"[HOME] ready 680 432")
            x, y = deep
            # Sample the active fill inside each bevel, not the outer stroke.
            frame = (85, 136, 204)
            desktop = witness("depth-two", lambda im: ui.panel(im, deep) and all(
                im.getpixel(p) == frame for p in ((x - 2, y + 64), (x + 681, y + 64), (x + 64, y + 433))))
            field = (x + 224, y + 44, x + 244, y + 104)
            background = desktop.crop(field)
            ui.choose("depth-limit-menu", "home", deep, height=432)
            logged(b"[HOME] depth limit")
            witness("depth-rejected", lambda im: ui.panel(im, deep) and im.crop(field) == background)
            # The parent has both its private editor and the inner Home.
            # Its panel is still exposed above the inner window.
            ui.choose("child-limit-menu", "was", nested)
            logged(b"[HOME] child limit 2")
            witness("sibling-rejected", lambda im: ui.panel(im, deep) and im.crop(field) == background)

        # Close only the first Home's outer decoration, with its clients live.
        ui.close(nested)
        go(988, 160)
        logged(b"[APPS] closed 2", count=n)
        logged(b"[HOME] subtree retired", count=n + int(quota))
        witness(f"retired-{n}", lambda im: im.crop(covered) == underneath and im.crop(text) == document)

    if restore:
        drag(80, 132)
        go(240, 60)
        key("shift", "c")
        witness("outer-responsive", lambda im: im.getpixel((88, 128)) == caret)
        key("ctrl", "z")
        witness("outer-undo", lambda im: im.crop(text) == document)
        logged(b"[APPS] saved 2", count=2)
