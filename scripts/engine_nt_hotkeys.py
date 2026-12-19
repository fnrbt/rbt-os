"""NT_HOTKEYS=1 in test_engine_windows.sh; the normal F12 restarts follow this check."""
from engine_windows import INK, same_ink


def check_hotkeys(ui, messages, texts):
    def edge(name, down):
        ui.input({'type': 'key', 'data': {'key': {'type': 'qcode', 'data': name}, 'down': down}})
        ui.drain_ps2()

    for i, message in enumerate(messages):
        original = texts[i].point(INK)
        ui.focus(i)
        ui.key('end')
        ui.key('backspace')
        ui.editor_ink(i, f'hotkey-edited-{i}', lambda ink: not same_ink(ink, original))
        if i == 0:
            ui.chord('shift', 'f12')
            # A plain press cannot restart a desktop that lost focus before break.
            edge('f12', True)
            ui.focus(1)
            ui.focus(0)
            edge('f12', False)
        else:
            # Ctrl predates this desktop's focus. PS/2 typematic sends another
            # make, even after Ctrl was released; it is still the same chord.
            ui.focus(0)
            edge('ctrl', True)
            ui.focus(1)
            edge('f12', True)
            edge('ctrl', False)
            edge('f12', True)
            edge('f12', False)
        ui.key('end')
        ui.key(message[-1])
        ui.editor_ink(i, f'hotkey-restored-{i}', lambda ink: same_ink(ink, original))
    print('NT: modified F12, typematic and interrupted F12 preserved both live editors', flush=True)
