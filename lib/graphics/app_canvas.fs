module AppCanvas

// Coordinates are client-local pixels, colors are XRGB. Drawing functions
// clip to the current frame and must not escape Paint.
type Canvas =
    { Width: int
      Height: int
      Fill: int -> int -> int -> int -> int -> unit
      Text: int -> int -> int -> string -> unit }

// The grant includes the tag and payload size. Only the document store
// accepts the larger limit; settings and other application state stay small.
let stateHeaderBytes = 8
let documentBytes = 256 * 1024

// Borrowed only for the duration of Load/Save. Offsets are in bytes.
// The editor's keymap and console glyphs are ASCII, one byte per column.
type Reader =
    { Size: int
      Word: int -> int
      Text: unit -> string option }

type Writer =
    { Word: int -> int -> unit
      Text: int -> string -> unit }

type Store =
    { Load: (Reader -> bool) -> bool
      Save: int -> (Writer -> unit) -> bool }

// Key receives evdev code and modifiers on press/repeat. Pointer receives
// position and current left-button state. True requests a new frame.
type App =
    { Attach: Store -> unit
      Paint: Canvas -> unit
      Key: int -> int -> bool
      Pointer: int -> int -> bool -> bool }
