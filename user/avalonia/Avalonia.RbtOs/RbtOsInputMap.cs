using Avalonia.Input;
using Avalonia.Input.Raw;

namespace Avalonia.RbtOs;

/// <summary>
/// Translates rbt-os scalar evdev input words (<c>lib/graphics/raw_surface.fs</c>) into Avalonia raw input events.
/// Zero X11 keysyms, zero xkbcommon, zero Wayland.
/// </summary>
public sealed class RbtOsInputMap
{
    private readonly IInputRoot _inputRoot;
    private readonly Action<bool>? _onFocusChanged;
    private readonly Action? _onCloseRequested;

    private Point _lastPointerPos;
    private RawInputModifiers _buttonMods;
    private RawInputModifiers _keyMods;
    private bool _shiftLeft;
    private bool _shiftRight;
    private bool _ctrlLeft;
    private bool _ctrlRight;
    private bool _altLeft;
    private bool _altRight;
    private bool _metaLeft;
    private bool _metaRight;
    private bool _capsLock;
    private ulong _timestamp;

    public RbtOsInputMap(
        IInputRoot inputRoot,
        Action<bool>? onFocusChanged = null,
        Action? onCloseRequested = null)
    {
        _inputRoot = inputRoot;
        _onFocusChanged = onFocusChanged;
        _onCloseRequested = onCloseRequested;
    }

    public Point LastPointerPosition => _lastPointerPos;
    public RawInputModifiers CurrentModifiers => _keyMods | _buttonMods;

    /// <summary>
    /// Decodes a single <see cref="RbtOsRawInput"/> word into zero or more Avalonia
    /// <see cref="RawInputEventArgs"/> events and updates modifier/pointer state.
    /// </summary>
    public IReadOnlyList<RawInputEventArgs> Process(RbtOsRawInput input, IInputDevice mouse, IKeyboardDevice keyboard)
    {
        var scalar = input.Scalar;
        if (scalar == 0 || scalar == -1)
            return Array.Empty<RawInputEventArgs>();

        var tag = scalar & RbtOsSurfaceAbi.TagMask;
        var ts = ++_timestamp;

        return tag switch
        {
            RbtOsSurfaceAbi.TagKey => ProcessKey(scalar, input.Mods, keyboard, ts),
            RbtOsSurfaceAbi.TagPointer => ProcessPointer(scalar, mouse, ts),
            RbtOsSurfaceAbi.TagButton => ProcessButton(scalar, mouse, ts),
            RbtOsSurfaceAbi.TagWheel => ProcessWheel(scalar, mouse, ts),
            RbtOsSurfaceAbi.TagFocus => ProcessFocus(scalar),
            RbtOsSurfaceAbi.TagClose => ProcessClose(),
            _ => Array.Empty<RawInputEventArgs>()
        };
    }

    private IReadOnlyList<RawInputEventArgs> ProcessKey(int scalar, int hostMods, IKeyboardDevice keyboard, ulong ts)
    {
        var code = scalar & 0xFFFF;
        var value = (scalar >> 16) & 0x3; // 0 = up, 1 = down, 2 = repeat
        var isDown = value != 0;

        UpdateModifierKeyState(code, isDown);
        var mods = CurrentModifiers | FromHostMods(hostMods);
        var key = MapEvdevToKey(code);
        var events = new List<RawInputEventArgs>(2);

        if (key != Key.None)
        {
            var physicalKey = MapEvdevToPhysicalKey(code);
            events.Add(new RawKeyEventArgs(
                keyboard,
                ts,
                _inputRoot,
                isDown ? RawKeyEventType.KeyDown : RawKeyEventType.KeyUp,
                key,
                mods,
                physicalKey,
                keySymbol: MapEvdevToText(code, IsShiftActive(mods), IsCapsLockActive(mods))));
        }

        if (isDown && (mods & (RawInputModifiers.Control | RawInputModifiers.Alt | RawInputModifiers.Meta)) == 0)
        {
            var text = MapEvdevToText(code, IsShiftActive(mods), IsCapsLockActive(mods));
            if (!string.IsNullOrEmpty(text))
            {
                events.Add(new RawTextInputEventArgs(keyboard, ts, _inputRoot, text));
            }
        }

        return events;
    }

    private IReadOnlyList<RawInputEventArgs> ProcessPointer(int scalar, IInputDevice mouse, ulong ts)
    {
        var x = scalar & 0xFFF;
        var y = (scalar >> 12) & 0xFFF;
        _lastPointerPos = new Point(x, y);
        return new RawInputEventArgs[]
        {
            new RawPointerEventArgs(
                mouse,
                ts,
                _inputRoot,
                RawPointerEventType.Move,
                _lastPointerPos,
                CurrentModifiers)
        };
    }

    private IReadOnlyList<RawInputEventArgs> ProcessButton(int scalar, IInputDevice mouse, ulong ts)
    {
        var code = scalar & 0xFFFF;
        var pressed = ((scalar >> 16) & 0x3) != 0;

        var (evtType, modFlag) = (code, pressed) switch
        {
            (RbtOsSurfaceAbi.BtnLeft, true) => (RawPointerEventType.LeftButtonDown, RawInputModifiers.LeftMouseButton),
            (RbtOsSurfaceAbi.BtnLeft, false) => (RawPointerEventType.LeftButtonUp, RawInputModifiers.LeftMouseButton),
            (RbtOsSurfaceAbi.BtnRight, true) => (RawPointerEventType.RightButtonDown, RawInputModifiers.RightMouseButton),
            (RbtOsSurfaceAbi.BtnRight, false) => (RawPointerEventType.RightButtonUp, RawInputModifiers.RightMouseButton),
            (RbtOsSurfaceAbi.BtnMiddle, true) => (RawPointerEventType.MiddleButtonDown, RawInputModifiers.MiddleMouseButton),
            (RbtOsSurfaceAbi.BtnMiddle, false) => (RawPointerEventType.MiddleButtonUp, RawInputModifiers.MiddleMouseButton),
            (RbtOsSurfaceAbi.BtnSide, true) => (RawPointerEventType.XButton1Down, RawInputModifiers.XButton1MouseButton),
            (RbtOsSurfaceAbi.BtnSide, false) => (RawPointerEventType.XButton1Up, RawInputModifiers.XButton1MouseButton),
            (RbtOsSurfaceAbi.BtnExtra, true) => (RawPointerEventType.XButton2Down, RawInputModifiers.XButton2MouseButton),
            (RbtOsSurfaceAbi.BtnExtra, false) => (RawPointerEventType.XButton2Up, RawInputModifiers.XButton2MouseButton),
            _ => ((RawPointerEventType)(-1), RawInputModifiers.None)
        };

        if ((int)evtType < 0)
            return Array.Empty<RawInputEventArgs>();

        if (pressed)
            _buttonMods |= modFlag;
        else
            _buttonMods &= ~modFlag;

        return new RawInputEventArgs[]
        {
            new RawPointerEventArgs(
                mouse,
                ts,
                _inputRoot,
                evtType,
                _lastPointerPos,
                CurrentModifiers)
        };
    }

    private IReadOnlyList<RawInputEventArgs> ProcessWheel(int scalar, IInputDevice mouse, ulong ts)
    {
        var vertical = RbtOsSurfaceAbi.SignExtend12(scalar & 0xFFF);
        var horizontal = RbtOsSurfaceAbi.SignExtend12((scalar >> 12) & 0xFFF);
        return new RawInputEventArgs[]
        {
            new RawMouseWheelEventArgs(
                mouse,
                ts,
                _inputRoot,
                _lastPointerPos,
                new Vector(horizontal, vertical),
                CurrentModifiers)
        };
    }

    private IReadOnlyList<RawInputEventArgs> ProcessFocus(int scalar)
    {
        var focused = (scalar & 1) != 0;
        if (!focused)
        {
            // Per lib/graphics/raw_surface.fs contract: release all held input on focus-out.
            _shiftLeft = _shiftRight = _ctrlLeft = _ctrlRight = false;
            _altLeft = _altRight = _metaLeft = _metaRight = false;
            _keyMods = RawInputModifiers.None;
            _buttonMods = RawInputModifiers.None;
        }
        _onFocusChanged?.Invoke(focused);
        return Array.Empty<RawInputEventArgs>();
    }

    private IReadOnlyList<RawInputEventArgs> ProcessClose()
    {
        _onCloseRequested?.Invoke();
        return Array.Empty<RawInputEventArgs>();
    }

    private void UpdateModifierKeyState(int code, bool isDown)
    {
        switch (code)
        {
            case EvdevKeys.KEY_LEFTSHIFT: _shiftLeft = isDown; break;
            case EvdevKeys.KEY_RIGHTSHIFT: _shiftRight = isDown; break;
            case EvdevKeys.KEY_LEFTCTRL: _ctrlLeft = isDown; break;
            case EvdevKeys.KEY_RIGHTCTRL: _ctrlRight = isDown; break;
            case EvdevKeys.KEY_LEFTALT: _altLeft = isDown; break;
            case EvdevKeys.KEY_RIGHTALT: _altRight = isDown; break;
            case EvdevKeys.KEY_LEFTMETA: _metaLeft = isDown; break;
            case EvdevKeys.KEY_RIGHTMETA: _metaRight = isDown; break;
            case EvdevKeys.KEY_CAPSLOCK when isDown: _capsLock = !_capsLock; break;
        }

        var mods = RawInputModifiers.None;
        if (_shiftLeft || _shiftRight) mods |= RawInputModifiers.Shift;
        if (_ctrlLeft || _ctrlRight) mods |= RawInputModifiers.Control;
        if (_altLeft || _altRight) mods |= RawInputModifiers.Alt;
        if (_metaLeft || _metaRight) mods |= RawInputModifiers.Meta;
        _keyMods = mods;
    }

    private bool IsShiftActive(RawInputModifiers mods) =>
        _shiftLeft || _shiftRight || (mods & RawInputModifiers.Shift) != 0;

    private bool IsCapsLockActive(RawInputModifiers mods) => _capsLock;

    public static RawInputModifiers FromHostMods(int hostMods)
    {
        var result = RawInputModifiers.None;
        if ((hostMods & RbtOsSurfaceAbi.ModShift) != 0) result |= RawInputModifiers.Shift;
        if ((hostMods & RbtOsSurfaceAbi.ModCtrl) != 0) result |= RawInputModifiers.Control;
        if ((hostMods & RbtOsSurfaceAbi.ModAlt) != 0) result |= RawInputModifiers.Alt;
        if ((hostMods & RbtOsSurfaceAbi.ModMeta) != 0) result |= RawInputModifiers.Meta;
        return result;
    }

    public static Key MapEvdevToKey(int code) => code switch
    {
        EvdevKeys.KEY_ESC => Key.Escape,
        EvdevKeys.KEY_1 => Key.D1,
        EvdevKeys.KEY_2 => Key.D2,
        EvdevKeys.KEY_3 => Key.D3,
        EvdevKeys.KEY_4 => Key.D4,
        EvdevKeys.KEY_5 => Key.D5,
        EvdevKeys.KEY_6 => Key.D6,
        EvdevKeys.KEY_7 => Key.D7,
        EvdevKeys.KEY_8 => Key.D8,
        EvdevKeys.KEY_9 => Key.D9,
        EvdevKeys.KEY_0 => Key.D0,
        EvdevKeys.KEY_MINUS => Key.OemMinus,
        EvdevKeys.KEY_EQUAL => Key.OemPlus,
        EvdevKeys.KEY_BACKSPACE => Key.Back,
        EvdevKeys.KEY_TAB => Key.Tab,
        EvdevKeys.KEY_Q => Key.Q,
        EvdevKeys.KEY_W => Key.W,
        EvdevKeys.KEY_E => Key.E,
        EvdevKeys.KEY_R => Key.R,
        EvdevKeys.KEY_T => Key.T,
        EvdevKeys.KEY_Y => Key.Y,
        EvdevKeys.KEY_U => Key.U,
        EvdevKeys.KEY_I => Key.I,
        EvdevKeys.KEY_O => Key.O,
        EvdevKeys.KEY_P => Key.P,
        EvdevKeys.KEY_LEFTBRACE => Key.OemOpenBrackets,
        EvdevKeys.KEY_RIGHTBRACE => Key.OemCloseBrackets,
        EvdevKeys.KEY_ENTER => Key.Return,
        EvdevKeys.KEY_LEFTCTRL => Key.LeftCtrl,
        EvdevKeys.KEY_A => Key.A,
        EvdevKeys.KEY_S => Key.S,
        EvdevKeys.KEY_D => Key.D,
        EvdevKeys.KEY_F => Key.F,
        EvdevKeys.KEY_G => Key.G,
        EvdevKeys.KEY_H => Key.H,
        EvdevKeys.KEY_J => Key.J,
        EvdevKeys.KEY_K => Key.K,
        EvdevKeys.KEY_L => Key.L,
        EvdevKeys.KEY_SEMICOLON => Key.OemSemicolon,
        EvdevKeys.KEY_APOSTROPHE => Key.OemQuotes,
        EvdevKeys.KEY_GRAVE => Key.OemTilde,
        EvdevKeys.KEY_LEFTSHIFT => Key.LeftShift,
        EvdevKeys.KEY_BACKSLASH => Key.OemBackslash,
        EvdevKeys.KEY_Z => Key.Z,
        EvdevKeys.KEY_X => Key.X,
        EvdevKeys.KEY_C => Key.C,
        EvdevKeys.KEY_V => Key.V,
        EvdevKeys.KEY_B => Key.B,
        EvdevKeys.KEY_N => Key.N,
        EvdevKeys.KEY_M => Key.M,
        EvdevKeys.KEY_COMMA => Key.OemComma,
        EvdevKeys.KEY_DOT => Key.OemPeriod,
        EvdevKeys.KEY_SLASH => Key.OemQuestion,
        EvdevKeys.KEY_RIGHTSHIFT => Key.RightShift,
        EvdevKeys.KEY_LEFTALT => Key.LeftAlt,
        EvdevKeys.KEY_SPACE => Key.Space,
        EvdevKeys.KEY_CAPSLOCK => Key.CapsLock,
        EvdevKeys.KEY_F1 => Key.F1,
        EvdevKeys.KEY_F2 => Key.F2,
        EvdevKeys.KEY_F3 => Key.F3,
        EvdevKeys.KEY_F4 => Key.F4,
        EvdevKeys.KEY_F5 => Key.F5,
        EvdevKeys.KEY_F6 => Key.F6,
        EvdevKeys.KEY_F7 => Key.F7,
        EvdevKeys.KEY_F8 => Key.F8,
        EvdevKeys.KEY_F9 => Key.F9,
        EvdevKeys.KEY_F10 => Key.F10,
        EvdevKeys.KEY_F11 => Key.F11,
        EvdevKeys.KEY_F12 => Key.F12,
        EvdevKeys.KEY_RIGHTCTRL => Key.RightCtrl,
        EvdevKeys.KEY_RIGHTALT => Key.RightAlt,
        EvdevKeys.KEY_HOME => Key.Home,
        EvdevKeys.KEY_UP => Key.Up,
        EvdevKeys.KEY_PAGEUP => Key.PageUp,
        EvdevKeys.KEY_LEFT => Key.Left,
        EvdevKeys.KEY_RIGHT => Key.Right,
        EvdevKeys.KEY_END => Key.End,
        EvdevKeys.KEY_DOWN => Key.Down,
        EvdevKeys.KEY_PAGEDOWN => Key.PageDown,
        EvdevKeys.KEY_INSERT => Key.Insert,
        EvdevKeys.KEY_DELETE => Key.Delete,
        EvdevKeys.KEY_LEFTMETA => Key.LWin,
        EvdevKeys.KEY_RIGHTMETA => Key.RWin,
        EvdevKeys.KEY_KP0 => Key.NumPad0,
        EvdevKeys.KEY_KP1 => Key.NumPad1,
        EvdevKeys.KEY_KP2 => Key.NumPad2,
        EvdevKeys.KEY_KP3 => Key.NumPad3,
        EvdevKeys.KEY_KP4 => Key.NumPad4,
        EvdevKeys.KEY_KP5 => Key.NumPad5,
        EvdevKeys.KEY_KP6 => Key.NumPad6,
        EvdevKeys.KEY_KP7 => Key.NumPad7,
        EvdevKeys.KEY_KP8 => Key.NumPad8,
        EvdevKeys.KEY_KP9 => Key.NumPad9,
        EvdevKeys.KEY_KPENTER => Key.Return,
        EvdevKeys.KEY_KPPLUS => Key.Add,
        EvdevKeys.KEY_KPMINUS => Key.Subtract,
        EvdevKeys.KEY_KPASTERISK => Key.Multiply,
        EvdevKeys.KEY_KPSLASH => Key.Divide,
        EvdevKeys.KEY_KPDOT => Key.Decimal,
        _ => Key.None
    };

    public static PhysicalKey MapEvdevToPhysicalKey(int code) => code switch
    {
        EvdevKeys.KEY_ESC => PhysicalKey.Escape,
        EvdevKeys.KEY_1 => PhysicalKey.Digit1,
        EvdevKeys.KEY_2 => PhysicalKey.Digit2,
        EvdevKeys.KEY_3 => PhysicalKey.Digit3,
        EvdevKeys.KEY_4 => PhysicalKey.Digit4,
        EvdevKeys.KEY_5 => PhysicalKey.Digit5,
        EvdevKeys.KEY_6 => PhysicalKey.Digit6,
        EvdevKeys.KEY_7 => PhysicalKey.Digit7,
        EvdevKeys.KEY_8 => PhysicalKey.Digit8,
        EvdevKeys.KEY_9 => PhysicalKey.Digit9,
        EvdevKeys.KEY_0 => PhysicalKey.Digit0,
        EvdevKeys.KEY_MINUS => PhysicalKey.Minus,
        EvdevKeys.KEY_EQUAL => PhysicalKey.Equal,
        EvdevKeys.KEY_BACKSPACE => PhysicalKey.Backspace,
        EvdevKeys.KEY_TAB => PhysicalKey.Tab,
        EvdevKeys.KEY_Q => PhysicalKey.Q,
        EvdevKeys.KEY_W => PhysicalKey.W,
        EvdevKeys.KEY_E => PhysicalKey.E,
        EvdevKeys.KEY_R => PhysicalKey.R,
        EvdevKeys.KEY_T => PhysicalKey.T,
        EvdevKeys.KEY_Y => PhysicalKey.Y,
        EvdevKeys.KEY_U => PhysicalKey.U,
        EvdevKeys.KEY_I => PhysicalKey.I,
        EvdevKeys.KEY_O => PhysicalKey.O,
        EvdevKeys.KEY_P => PhysicalKey.P,
        EvdevKeys.KEY_LEFTBRACE => PhysicalKey.BracketLeft,
        EvdevKeys.KEY_RIGHTBRACE => PhysicalKey.BracketRight,
        EvdevKeys.KEY_ENTER => PhysicalKey.Enter,
        EvdevKeys.KEY_LEFTCTRL => PhysicalKey.ControlLeft,
        EvdevKeys.KEY_A => PhysicalKey.A,
        EvdevKeys.KEY_S => PhysicalKey.S,
        EvdevKeys.KEY_D => PhysicalKey.D,
        EvdevKeys.KEY_F => PhysicalKey.F,
        EvdevKeys.KEY_G => PhysicalKey.G,
        EvdevKeys.KEY_H => PhysicalKey.H,
        EvdevKeys.KEY_J => PhysicalKey.J,
        EvdevKeys.KEY_K => PhysicalKey.K,
        EvdevKeys.KEY_L => PhysicalKey.L,
        EvdevKeys.KEY_SEMICOLON => PhysicalKey.Semicolon,
        EvdevKeys.KEY_APOSTROPHE => PhysicalKey.Quote,
        EvdevKeys.KEY_GRAVE => PhysicalKey.Backquote,
        EvdevKeys.KEY_LEFTSHIFT => PhysicalKey.ShiftLeft,
        EvdevKeys.KEY_BACKSLASH => PhysicalKey.Backslash,
        EvdevKeys.KEY_Z => PhysicalKey.Z,
        EvdevKeys.KEY_X => PhysicalKey.X,
        EvdevKeys.KEY_C => PhysicalKey.C,
        EvdevKeys.KEY_V => PhysicalKey.V,
        EvdevKeys.KEY_B => PhysicalKey.B,
        EvdevKeys.KEY_N => PhysicalKey.N,
        EvdevKeys.KEY_M => PhysicalKey.M,
        EvdevKeys.KEY_COMMA => PhysicalKey.Comma,
        EvdevKeys.KEY_DOT => PhysicalKey.Period,
        EvdevKeys.KEY_SLASH => PhysicalKey.Slash,
        EvdevKeys.KEY_RIGHTSHIFT => PhysicalKey.ShiftRight,
        EvdevKeys.KEY_LEFTALT => PhysicalKey.AltLeft,
        EvdevKeys.KEY_SPACE => PhysicalKey.Space,
        EvdevKeys.KEY_CAPSLOCK => PhysicalKey.CapsLock,
        EvdevKeys.KEY_RIGHTCTRL => PhysicalKey.ControlRight,
        EvdevKeys.KEY_RIGHTALT => PhysicalKey.AltRight,
        EvdevKeys.KEY_HOME => PhysicalKey.Home,
        EvdevKeys.KEY_UP => PhysicalKey.ArrowUp,
        EvdevKeys.KEY_PAGEUP => PhysicalKey.PageUp,
        EvdevKeys.KEY_LEFT => PhysicalKey.ArrowLeft,
        EvdevKeys.KEY_RIGHT => PhysicalKey.ArrowRight,
        EvdevKeys.KEY_END => PhysicalKey.End,
        EvdevKeys.KEY_DOWN => PhysicalKey.ArrowDown,
        EvdevKeys.KEY_PAGEDOWN => PhysicalKey.PageDown,
        EvdevKeys.KEY_INSERT => PhysicalKey.Insert,
        EvdevKeys.KEY_DELETE => PhysicalKey.Delete,
        EvdevKeys.KEY_LEFTMETA => PhysicalKey.MetaLeft,
        EvdevKeys.KEY_RIGHTMETA => PhysicalKey.MetaRight,
        _ => PhysicalKey.None
    };

    /// <summary>
    /// Maps a Linux evdev keycode with US-ASCII shift/caps-lock state to printable text.
    /// </summary>
    public static string? MapEvdevToText(int code, bool shift, bool capsLock = false)
    {
        var upper = shift ^ capsLock;
        return code switch
        {
            EvdevKeys.KEY_A => upper ? "A" : "a",
            EvdevKeys.KEY_B => upper ? "B" : "b",
            EvdevKeys.KEY_C => upper ? "C" : "c",
            EvdevKeys.KEY_D => upper ? "D" : "d",
            EvdevKeys.KEY_E => upper ? "E" : "e",
            EvdevKeys.KEY_F => upper ? "F" : "f",
            EvdevKeys.KEY_G => upper ? "G" : "g",
            EvdevKeys.KEY_H => upper ? "H" : "h",
            EvdevKeys.KEY_I => upper ? "I" : "i",
            EvdevKeys.KEY_J => upper ? "J" : "j",
            EvdevKeys.KEY_K => upper ? "K" : "k",
            EvdevKeys.KEY_L => upper ? "L" : "l",
            EvdevKeys.KEY_M => upper ? "M" : "m",
            EvdevKeys.KEY_N => upper ? "N" : "n",
            EvdevKeys.KEY_O => upper ? "O" : "o",
            EvdevKeys.KEY_P => upper ? "P" : "p",
            EvdevKeys.KEY_Q => upper ? "Q" : "q",
            EvdevKeys.KEY_R => upper ? "R" : "r",
            EvdevKeys.KEY_S => upper ? "S" : "s",
            EvdevKeys.KEY_T => upper ? "T" : "t",
            EvdevKeys.KEY_U => upper ? "U" : "u",
            EvdevKeys.KEY_V => upper ? "V" : "v",
            EvdevKeys.KEY_W => upper ? "W" : "w",
            EvdevKeys.KEY_X => upper ? "X" : "x",
            EvdevKeys.KEY_Y => upper ? "Y" : "y",
            EvdevKeys.KEY_Z => upper ? "Z" : "z",
            EvdevKeys.KEY_1 => shift ? "!" : "1",
            EvdevKeys.KEY_2 => shift ? "@" : "2",
            EvdevKeys.KEY_3 => shift ? "#" : "3",
            EvdevKeys.KEY_4 => shift ? "$" : "4",
            EvdevKeys.KEY_5 => shift ? "%" : "5",
            EvdevKeys.KEY_6 => shift ? "^" : "6",
            EvdevKeys.KEY_7 => shift ? "&" : "7",
            EvdevKeys.KEY_8 => shift ? "*" : "8",
            EvdevKeys.KEY_9 => shift ? "(" : "9",
            EvdevKeys.KEY_0 => shift ? ")" : "0",
            EvdevKeys.KEY_MINUS => shift ? "_" : "-",
            EvdevKeys.KEY_EQUAL => shift ? "+" : "=",
            EvdevKeys.KEY_LEFTBRACE => shift ? "{" : "[",
            EvdevKeys.KEY_RIGHTBRACE => shift ? "}" : "]",
            EvdevKeys.KEY_BACKSLASH => shift ? "|" : "\\",
            EvdevKeys.KEY_SEMICOLON => shift ? ":" : ";",
            EvdevKeys.KEY_APOSTROPHE => shift ? "\"" : "'",
            EvdevKeys.KEY_GRAVE => shift ? "~" : "`",
            EvdevKeys.KEY_COMMA => shift ? "<" : ",",
            EvdevKeys.KEY_DOT => shift ? ">" : ".",
            EvdevKeys.KEY_SLASH => shift ? "?" : "/",
            EvdevKeys.KEY_SPACE => " ",
            EvdevKeys.KEY_KP0 => "0",
            EvdevKeys.KEY_KP1 => "1",
            EvdevKeys.KEY_KP2 => "2",
            EvdevKeys.KEY_KP3 => "3",
            EvdevKeys.KEY_KP4 => "4",
            EvdevKeys.KEY_KP5 => "5",
            EvdevKeys.KEY_KP6 => "6",
            EvdevKeys.KEY_KP7 => "7",
            EvdevKeys.KEY_KP8 => "8",
            EvdevKeys.KEY_KP9 => "9",
            EvdevKeys.KEY_KPPLUS => "+",
            EvdevKeys.KEY_KPMINUS => "-",
            EvdevKeys.KEY_KPASTERISK => "*",
            EvdevKeys.KEY_KPSLASH => "/",
            EvdevKeys.KEY_KPDOT => ".",
            _ => null
        };
    }
}

/// <summary>
/// Standard Linux evdev keycodes (subset matching <c>linux/input-event-codes.h</c>).
/// </summary>
public static class EvdevKeys
{
    public const int KEY_ESC = 1;
    public const int KEY_1 = 2;
    public const int KEY_2 = 3;
    public const int KEY_3 = 4;
    public const int KEY_4 = 5;
    public const int KEY_5 = 6;
    public const int KEY_6 = 7;
    public const int KEY_7 = 8;
    public const int KEY_8 = 9;
    public const int KEY_9 = 10;
    public const int KEY_0 = 11;
    public const int KEY_MINUS = 12;
    public const int KEY_EQUAL = 13;
    public const int KEY_BACKSPACE = 14;
    public const int KEY_TAB = 15;
    public const int KEY_Q = 16;
    public const int KEY_W = 17;
    public const int KEY_E = 18;
    public const int KEY_R = 19;
    public const int KEY_T = 20;
    public const int KEY_Y = 21;
    public const int KEY_U = 22;
    public const int KEY_I = 23;
    public const int KEY_O = 24;
    public const int KEY_P = 25;
    public const int KEY_LEFTBRACE = 26;
    public const int KEY_RIGHTBRACE = 27;
    public const int KEY_ENTER = 28;
    public const int KEY_LEFTCTRL = 29;
    public const int KEY_A = 30;
    public const int KEY_S = 31;
    public const int KEY_D = 32;
    public const int KEY_F = 33;
    public const int KEY_G = 34;
    public const int KEY_H = 35;
    public const int KEY_J = 36;
    public const int KEY_K = 37;
    public const int KEY_L = 38;
    public const int KEY_SEMICOLON = 39;
    public const int KEY_APOSTROPHE = 40;
    public const int KEY_GRAVE = 41;
    public const int KEY_LEFTSHIFT = 42;
    public const int KEY_BACKSLASH = 43;
    public const int KEY_Z = 44;
    public const int KEY_X = 45;
    public const int KEY_C = 46;
    public const int KEY_V = 47;
    public const int KEY_B = 48;
    public const int KEY_N = 49;
    public const int KEY_M = 50;
    public const int KEY_COMMA = 51;
    public const int KEY_DOT = 52;
    public const int KEY_SLASH = 53;
    public const int KEY_RIGHTSHIFT = 54;
    public const int KEY_KPASTERISK = 55;
    public const int KEY_LEFTALT = 56;
    public const int KEY_SPACE = 57;
    public const int KEY_CAPSLOCK = 58;
    public const int KEY_F1 = 59;
    public const int KEY_F2 = 60;
    public const int KEY_F3 = 61;
    public const int KEY_F4 = 62;
    public const int KEY_F5 = 63;
    public const int KEY_F6 = 64;
    public const int KEY_F7 = 65;
    public const int KEY_F8 = 66;
    public const int KEY_F9 = 67;
    public const int KEY_F10 = 68;
    public const int KEY_KP7 = 71;
    public const int KEY_KP8 = 72;
    public const int KEY_KP9 = 73;
    public const int KEY_KPMINUS = 74;
    public const int KEY_KP4 = 75;
    public const int KEY_KP5 = 76;
    public const int KEY_KP6 = 77;
    public const int KEY_KPPLUS = 78;
    public const int KEY_KP1 = 79;
    public const int KEY_KP2 = 80;
    public const int KEY_KP3 = 81;
    public const int KEY_KP0 = 82;
    public const int KEY_KPDOT = 83;
    public const int KEY_F11 = 87;
    public const int KEY_F12 = 88;
    public const int KEY_KPENTER = 96;
    public const int KEY_RIGHTCTRL = 97;
    public const int KEY_KPSLASH = 98;
    public const int KEY_RIGHTALT = 100;
    public const int KEY_HOME = 102;
    public const int KEY_UP = 103;
    public const int KEY_PAGEUP = 104;
    public const int KEY_LEFT = 105;
    public const int KEY_RIGHT = 106;
    public const int KEY_END = 107;
    public const int KEY_DOWN = 108;
    public const int KEY_PAGEDOWN = 109;
    public const int KEY_INSERT = 110;
    public const int KEY_DELETE = 111;
    public const int KEY_LEFTMETA = 125;
    public const int KEY_RIGHTMETA = 126;
}
