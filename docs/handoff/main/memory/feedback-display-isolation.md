---
name: feedback-display-isolation
description: "NEVER run wine/GUI tests on DISPLAY :1 — it's the user's live desktop; use a private Xvfb (e.g. :9)"
metadata: 
  node_type: memory
  type: feedback
  originSessionId: dbe0f9fe-a15c-4e11-8274-197946536fd9
---

DISPLAY :1 on this machine is the user's real, in-use MATE/VNC desktop (marco WM, panels, Firefox) — NOT a scratch display. Driving wine windows, xdotool clicks, and screenshots there dumps test windows onto their screen and steals their mouse/keyboard.

**Why:** the user interrupted twice: first about stray "program error" wine dialogs, then "stop it. use xvfb or something. i need to use the computer too."

**How to apply:** before any wine/GUI test run, start a private Xvfb (`Xvfb :9 -screen 0 1280x900x24 &`) and `export DISPLAY=:9` in every command. Never assume :1 is headless because xdpyinfo succeeds — check what's actually running on it. Clean up wine fully when done (`wineserver -k`, kill stray `.exe` procs). Note: bare Xvfb has no WM, so wine keyboard focus tricks that relied on marco's EWMH activation (see [[multiarch-win32]]) may not work; mouse clicks work regardless, and `wine explorer /desktop=name,WxH prog.exe` gives wine-internal focus management for keyboard input.

**CRITICAL gotcha:** NEVER use `pkill -f wine` / `pkill -9 -f wine` — the `-f` matches the full command line, and the bash script running it contains the word "wine", so pkill kills its OWN shell. Symptom: the command exits 1 with ZERO output and the redirect log is never created. Use `wineserver -k` to stop wine; to kill leftover apps use `wineserver -k` then kill specific PIDs (`pgrep -f 'foo.exe'`), never a pattern that matches "wine". Also: background `wine x.exe & disown` launched in one Bash tool call survives into later calls FINE (it was the pkill self-kill that made it look otherwise).
