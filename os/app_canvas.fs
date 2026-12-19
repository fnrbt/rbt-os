module AppCanvas

// Coordinates are client-local pixels, colors are XRGB. Drawing functions
// clip to the current frame and must not escape Paint.
type Canvas =
    { Width: int
      Height: int
      Fill: int -> int -> int -> int -> int -> unit
      Text: int -> int -> int -> string -> unit }

// Key receives evdev code and modifiers on press/repeat. Pointer receives
// position and current left-button state. True requests a new frame.
type App =
    { Paint: Canvas -> unit
      Key: int -> int -> bool
      Pointer: int -> int -> bool -> bool }
