def exercise(witness, drag, go, key, logged, mode):
    restore = mode == "home-life-restore"
    caret = (122, 172, 250)
    outer = (0, 0)
    nested = (256, 192)
    # A decorated window leaves 4 pixels for its right and bottom edges.
    deep = (256 + 720 - 680 - 4, 192 + 512 - 432 - 4)

    def panel(im, origin):
        x, y = origin
        return (im.getpixel((x + 240, y + 34)) == (38, 75, 135)
                and im.getpixel((x + 240, y + 35)) == (104, 160, 230))

    def choose(name, origin, row):
        x, y = origin
        drag(x + 32, y + 18)
        menu = witness(name, lambda im: im.getpixel((x + 240, y + 52)) == (255, 255, 255)
                       and im.getpixel((x + 240, y + 90)) == (55, 107, 185))
        drag(x + 96, y + 90 + row * 28)
        return menu.crop((x + 16, y + 194, x + 184, y + 210))  # Row 4 label.

    witness("desktop", lambda im: panel(im, outer))
    unbound = choose("outer-menu", outer, 0)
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
    sample = parent.crop((98, 128, 208, 144))
    suffix = parent.crop((106, 128, 208, 144))  # Exclude both caret positions after typing.
    covered = (256, 192, 976, 704)
    underneath = parent.crop(covered)
    clone_text = (498, 400, 608, 416)  # (256,192) + (192,176) + editor inset (48,32) + 2px.

    rounds = 4 if restore else 1
    for n in range(1, rounds + 1):
        if choose(f"home-menu-{n}", outer, 3) != unbound:
            raise RuntimeError("nested clone changed the outer Home catalog")
        witness(f"nested-{n}", lambda im: panel(im, nested))
        logged(b"[HOME] ready 720 512", count=n)
        if not restore:
            if choose("clone-menu", nested, 4) != unbound:
                raise RuntimeError("nested editor already cloned on first boot")
            logged(b"[HOME] binding 4 1")
        if choose(f"private-menu-{n}", nested, 4) == unbound:
            raise RuntimeError("missing private editor in nested catalog")
        logged(b"[HOME] launch F# editor (private)", count=n)
        logged(b"[APPS] ready 2 480 320", count=n + 1)
        witness(f"private-fresh-{n}", lambda im: im.getpixel((496, 400)) == caret
                and im.crop(clone_text) == sample and im.crop(text) == document)
        key("shift", "a")
        witness(f"private-edit-{n}", lambda im: im.getpixel((504, 400)) == caret
                and im.crop((506, 400, 608, 416)) != suffix
                and im.crop(text) == document)

        quota = restore and n == rounds
        if quota:
            choose("depth-menu", nested, 3)
            logged(b"[HOME] ready 680 432")
            x, y = deep
            frame = (51, 94, 147)
            desktop = witness("depth-two", lambda im: panel(im, deep) and all(
                im.getpixel(p) == frame for p in ((x - 1, y + 64), (x + 680, y + 64), (x + 64, y + 432))))
            field = (x + 224, y + 44, x + 244, y + 104)
            background = desktop.crop(field)
            choose("depth-limit-menu", deep, 3)
            logged(b"[HOME] depth limit")
            witness("depth-rejected", lambda im: panel(im, deep) and im.crop(field) == background)
            # The parent has both its private editor and the inner Home.
            # Its panel is still exposed above the inner window.
            choose("child-limit-menu", nested, 1)
            logged(b"[HOME] child limit 2")
            witness("sibling-rejected", lambda im: panel(im, deep) and im.crop(field) == background)

        # Close only the first Home's outer decoration, with its clients live.
        drag(966, 181)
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
