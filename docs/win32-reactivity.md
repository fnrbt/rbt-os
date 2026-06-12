# Win32 and fine-grained reactivity: an experience report

This documents what we learned building a SolidJS-style reactive core
(`examples/win32/reactive.fs`) and wiring it to raw Win32 controls
(`examples/win32/win32ui.fs`), validated against the 7GUIs tasks
(`demo_counter.fs`, `demo_temp.fs`, `demo_timer.fs`) and a Control Spy-style
widget gallery (`demo_widgets.fs`). Everything below was hit in practice; none
of it is speculative. Part I is the analysis; **Part II is an experiment log**
— each mismatch identified in Part I was subsequently reproduced, solved or
bridged, and verified under wine with a dedicated experiment
(`examples/win32/exp_*.fs`). Where Part I says "must be built", Part II
builds it and records what happened.

The one-sentence conclusion: **Win32 is a better host for fine-grained
reactivity than its reputation suggests — its retained controls and its
damage/paint split line up almost exactly with Solid's push-pull model — but
it is missing an ownership tree, list reconciliation, layout, and consistent
echo-free setters, and each of those has to be supplied or designed around.**

---

## 1. The model being mapped

SolidJS's runtime, reduced to what matters here:

- **Signals** — `createSignal` returns a readable/writable cell. Reading one
  inside a tracked computation subscribes that computation.
- **Memos** — `createMemo` is a cached derived value. It is **lazy**: marked
  stale on upstream change, recomputed only when read. This is what makes a
  diamond (`a → b`, `a → c`, `b & c → effect`) run the effect once per change.
- **Effects** — `createEffect` is an eager computation run for its side
  effects. Each re-run first **reconciles dependencies** (unsubscribe from
  everything read last time, resubscribe to what is read this time), so an
  effect is only ever subscribed to what it currently reads.
- **Batching** — `batch` defers effect flushes so N writes cause one run.
- **Push-pull** — writes push staleness down the graph; actual recomputation
  is pulled by readers (memos) or by the effect queue flush.

The defining property: **no diffing, no virtual tree**. A change runs exactly
the effects that depend on it, and each effect updates exactly the retained
node(s) it owns. This requires the host UI to provide *retained objects with
identity that can be mutated in place* — which the DOM provides, and which,
it turns out, Win32 provides too.

## 2. Inventory: what Win32 gives you

The facilities relevant to a reactive binding, as actually used:

**Identity.** The `HWND`. Every control is a retained object with stable
identity, its own state, and its own screen region. This is the exact
analogue of a DOM node, and it is why fine-grained binding works at all.

**Sinks (push targets).** Mutations that update one control in place:

| Operation | Effect |
|---|---|
| `SetWindowText` | repaints just that control |
| `BM_SETCHECK`, `LB_SETCURSEL`, `CB_SETCURSEL`, `TBM_SETPOS`, `PBM_SETPOS` | per-control state via `SendMessage` |
| `EnableWindow`, `ShowWindow` | per-control flags |
| `MoveWindow` / `DeferWindowPos` | geometry |
| `InvalidateRect` | mark a region of a custom-drawn area stale |

**Sources (events).** All notifications arrive on the parent's window
procedure, already routed: `WM_COMMAND` carries `(control id, notification
code)` in `wParam` and the child `HWND` in `lParam` — `BN_CLICKED`,
`EN_CHANGE`, `LBN_SELCHANGE`, `CBN_SELCHANGE`. Trackbars are the odd one out
and report through `WM_HSCROLL` with the `HWND` in `lParam` and **no control
id**, so they need a second, hwnd-keyed dispatch table (`HscList` in
win32ui.fs). `WM_TIMER` provides ticks. This parent-side routing is
effectively event delegation, which is also how Solid binds DOM events.

**Pull hooks.** Places where the OS asks *you* for output: `WM_PAINT` (draw
the stale region), `WM_CTLCOLORSTATIC`/`WM_CTLCOLORBTN` (supply a brush for a
child about to paint), `WM_ERASEBKGND`. These matter — see §5.

**Built-in coalescing.** `WM_PAINT` is not a queued message: invalidated
regions accumulate in the window's update region and paint is generated only
when the queue is otherwise empty. `WM_TIMER` similarly never stacks. This is
free, OS-level batching of the *pixel* layer.

**A synchronous, single-threaded event loop.** `GetMessage` →
`DispatchMessage` → your wndproc. Solid's semantics assume synchronous,
non-concurrent propagation; the message loop guarantees it. There is no
tearing and no need for any scheduling machinery beyond an effect queue.

## 3. What maps cleanly

### 3.1 Effect → `SetWindowText` is the perfect fine-grained sink

```fsharp
let count = createSignal 0
addButton "Count" 140 30 100 30 (fun _ -> set count (get count + 1))
createEffect (fun () -> setInt lbl (get count))
```

One signal, one effect, one control. The OS invalidates and repaints exactly
that STATIC's rectangle. There is nothing to diff and no tree to walk —
the granularity of Solid's reactivity and the granularity of Win32's
invalidation are the *same size*. This is the core of the fit.

### 3.2 Notifications → signals

Every control notification becomes `set someSignal value` in a handler. The
handler runs inside `DispatchMessage`, propagation is synchronous, and any
effects it triggers complete before the next message is pulled. The mental
model "event → write → effects settle → control repaints on queue idle" holds
exactly, with the OS supplying the last step.

### 3.3 The damage/paint split *is* push-pull

This is the deepest alignment and worth spelling out. For custom-drawn
output (the Timer demo's gauge), the reactive flow is:

```fsharp
// push: when inputs change, mark ONLY the gauge rectangle stale
createEffect (fun () -> get elapsed; get duration; damage 22 18 304 32)
// pull: WM_PAINT (coalesced by the OS) re-reads the signals and draws.
// (these gets are untracked reads — no listener is active during paint)
onPaintArea (fun hdc -> drawGauge hdc (get elapsed) (get duration))
```

The effect does not draw. It *invalidates* — push-phase, cheap, just marks
staleness. The OS coalesces any number of invalidations and issues one
`WM_PAINT` when the queue idles, and the paint callback recomputes from
current values — pull-phase. That is precisely a memo's semantics (stale
marking + lazy recomputation + coalescing of redundant recomputes) enforced
by the platform. Two timer ticks inside one message-queue stall produce one
repaint, automatically. Windows' damage model, which predates all of this by
decades, is structurally a lazy memo over the framebuffer.

`WM_CTLCOLORSTATIC` is the same shape: you do not push a color property at a
label; the label pulls a brush from the parent while painting. A reactive
color binding is therefore "signal read inside the CTLCOLOR handler +
`InvalidateRect` the control when the signal changes" — invalidate-then-pull
again, not set-property.

### 3.4 OS paint coalescing complements (doesn't replace) `batch`

Two layers of batching exist and they compose:

- **`batch` (framework)** prevents redundant *effect executions* when several
  signals are written together.
- **Update-region accumulation (OS)** prevents redundant *pixel work* when
  several effects each invalidate or each `SetWindowText`.

Even without `batch`, N effects writing N different controls inside one
handler produce N small repaints after the handler returns, not N
synchronous full repaints. The OS gives you render batching for free; the
framework's `batch` is only about not running computations twice.

### 3.5 Controls as uncontrolled inputs with signal mirrors

EDIT, LISTBOX, trackbar etc. own their state (text, selection, position)
exactly like DOM form elements. The binding that worked: leave the control
uncontrolled, mirror its state into a signal in the notification handler,
and let everything downstream be reactive:

```fsharp
let tb = addTrackbar 180 120 260 30 (fun self -> set v (trackPos self))
createEffect (fun () -> setProgress pb (get v))   // fan-out: two effects,
createEffect (fun () -> setInt vl (get v))        // two controls, no diffing
```

## 4. What almost maps, but not quite

### 4.1 The echo problem: sinks that are also sources

In the DOM, programmatic writes do not fire input events: setting
`input.value` does not dispatch `input`. Win32 is **inconsistent** here:

| Setter | Echoes a notification? |
|---|---|
| `SetWindowText` on EDIT | **yes — fires `EN_CHANGE`** |
| `BM_SETCHECK` | no |
| `LB_SETCURSEL` / `CB_SETCURSEL` | no |
| `TBM_SETPOS` | no |

So a bidirectional binding through an EDIT is a feedback loop the framework
cannot see. The temperature converter hit this immediately: typing in
Celsius updates Fahrenheit, whose `EN_CHANGE` would update Celsius back,
truncating what you are typing. The workaround is a manual re-entrancy
guard:

```fsharp
fld.c <- addEdit "" 24 28 64 24 (fun self ->
    if busy.value = 0 then
        busy.value <- 1
        setInt fld.f (getInt self * 9 / 5 + 32)
        busy.value <- 0)
```

A serious binding layer should bake this in: route every programmatic EDIT
write through a wrapper that sets a per-control "self-write" flag the
notification handler checks. Solid never needs this because its host has the
no-echo property uniformly. This is the single most practical mismatch.

**RESOLVED at the binding layer** (experiments 1a–1c, Part II). `win32ui`
now keeps a `selfWrite` counter raised by every programmatic text write
(`setText`/`setInt`/`setTextPtr`); the `WM_COMMAND` dispatcher drops
`EN_CHANGE` while it is non-zero. The bracket is airtight because the echo is
delivered *synchronously nested inside* `SetWindowText` (verified by probe —
no message pumping can interleave a genuine keystroke). Why not `batch`? A
batch changes when effect *computations* flush; the echo is a *source event*
that has already re-entered before the write returns, indistinguishable from
user input downstream. Only provenance at the write site can mark it. The
demo converter now ships with no user-code guard, and the lossy round-trip
case (37 °C → 98 °F → would-be 36 °C) leaves the user's "37" intact.

### 4.2 Paint granularity: per-window render, per-rect damage

`InvalidateRect` lets the push side be as fine as you like, but the pull
side — `WM_PAINT` — is **per window**, and `BeginPaint` hands you the union
of all damage. So for custom drawing there is one render callback per
window, not one per visual element. The choice is:

- **One window, one `onPaint`, fine damage** (what we did): effects damage
  precise rects; the single paint callback redraws the update region. The
  clip region keeps pixel cost proportional to damage, but the *drawing
  code* re-executes as a unit. Coarser than Solid, where each render effect
  owns its node.
- **One child HWND per drawn element**: restores per-element granularity
  (each child gets its own WM_PAINT) at the cost of a window handle, a
  wndproc dispatch, and clipping interactions per element. Win32 windows are
  heavyweight compared to DOM nodes; hundreds are fine, tens of thousands
  are not.

In practice the hybrid is right: real controls for real widgets, one
custom-paint surface per *cohesive* drawn region (a gauge, a chart), with
signal-driven damage. Double-buffer the paint (`CreateCompatibleDC` +
`BitBlt`) or each repaint flickers through the erase step.

### 4.3 Visibility switching vs. conditional rendering

Solid's `<Show>` creates and destroys nodes. The Win32 analogue
(`CreateWindow`/`DestroyWindow`) is expensive, loses control state (EDIT
text, selection, scroll position, focus), and interacts badly with focus.
What works instead is the old dialog idiom: **create everything once, toggle
`ShowWindow`** — which is what the widget gallery does for its sections.

But visibility switching leaks the platform's painting model. Hiding a child
invalidates its rect in the parent — except the parent has
`WS_CLIPCHILDREN` (needed so full-surface custom paints don't draw over
controls), which clips *visible children* out of the parent's erase. A
`BS_GROUPBOX` paints only its frame and title, never its interior. Net
effect: reveal a group box over a region where other (now-hidden) controls
were drawn, and their pixels survive inside the frame — nobody is
responsible for that region. Invalidating the group box does nothing; it
still won't paint its interior. The working sequence is:

```
hide ALL section controls
InvalidateRect(parent, NULL, TRUE)   // whole pane is now unclipped
UpdateWindow(parent)                  // synchronous erase, clean slate
show the new section's controls       // each paints itself fresh
```

There is no DOM equivalent of this; the compositor owns erasure there. Any
reactive visibility primitive on Win32 has to encode this dance.

### 4.4 Timers: coalescing cuts both ways

`WM_TIMER` never stacks in the queue, so a busy UI thread drops ticks rather
than building a backlog — free throttling, which is usually what you want
driving a signal. The cost is cadence jitter; an `elapsed` signal
incremented per tick (as in the Timer demo) drifts under load. For accuracy
the tick handler should read a real clock and set the signal to *measured*
elapsed time, keeping the tick purely as a "wake up and resample" edge.

## 5. What is genuinely different and needs design

### 5.1 No ownership tree → no automatic disposal

Solid's hidden backbone is the owner tree: every computation is created
under an owner, and disposing the owner disposes the subtree's
subscriptions. Win32 has a *window* tree with cascading destruction
(`DestroyWindow` destroys children), but our reactive graph floats free of
it. We never implemented disposal — affordable only because the demos'
controls and effects live for the process lifetime and section switching
hides rather than unmounts.

A real binding must bridge the two trees: registering each effect under the
HWND whose subtree it serves, and running `cleanNode` (full unsubscribe) for
all of them on `WM_NCDESTROY`. Without this, any create/destroy UI pattern
leaks subscriptions whose effects then write to dead HWNDs (harmless no-ops
at best, recycled-handle bugs at worst). This is the largest missing piece
between "demo" and "framework".

**PARTIALLY RESOLVED** (experiment 2). The core now has `dispose(node)` —
full source unsubscription plus neutralization, safe against the pending
queue — and the binding has `destroyCtrl`. The experiment runs two effects on
one signal, destroys both their labels but disposes only one effect: the
disposed effect stops permanently; the undisposed one keeps firing against
the dead HWND on every subsequent write (the leak, made visible). What
remains open is the *automatic* half: hooking child-window destruction
(`WM_NCDESTROY` arrives at the child's own wndproc, which standard controls
own, so it needs either subclassing or an ownership registry keyed by HWND
checked from `destroyCtrl`). Manual pairing is fully workable; automatic
disposal is bookkeeping, not a platform obstacle.

### 5.2 Lists live *inside* controls and need imperative reconciliation

Solid's `<For>` keyed-reconciles child nodes against an array. Win32's list
surfaces (LISTBOX, COMBOBOX, ListView) hold their items internally, mutated
via messages (`LB_ADDSTRING`, `LB_DELETESTRING`, `LB_INSERTSTRING`). The
items are not HWNDs; there is nothing for per-item effects to bind to. A
reactive list therefore needs a reconciler effect: diff the new array
against a shadow copy and emit minimal insert/delete messages — preserving
selection and scroll, which wholesale repopulation destroys. (For big data,
LVS_OWNERDATA virtual lists invert control — the control pulls item text on
demand — which again fits the damage/pull model nicely: data change →
`ListView_RedrawItems`.)

**RESOLVED** (experiment 3). A keyed reconciler now exists: trim the common
prefix and suffix of the old/new key lists, delete the stale middle, insert
the new middle, and restore the selection **by key** — because
`LB_GETCURSEL` is an *index*, not an identity, so even a perfect minimal
edit silently moves the selection onto a different item when anything is
inserted above it. Measured: each single mutation (head-insert, remove,
append) cost exactly 1 listbox message vs ~11 for repopulation, and the
selection followed its item through three index-shifting mutations. One
implementation note worth recording: the signals in this core carry ints
only, so list *state* lives in module variables and a **version signal**
triggers the reconcile effect — the signal graph carries change
notification, not the data. This is a general pattern for structured state
over a scalar-signal core.

### 5.3 No layout engine

DOM reflow is an invisible, automatic consequence of content change; Win32
children sit at fixed pixel rects until someone calls `MoveWindow`. Reactive
*content* therefore does not produce reactive *geometry*: a label whose text
grows just clips. Options, in increasing effort: size everything generously
at creation (what the demos do); measure on change
(`GetTextExtentPoint32`) and `MoveWindow` from the same effect that sets the
text; or a real constraint pass driven by a signal at the window level
(`WM_SIZE` → size signal → layout effect using `DeferWindowPos` to batch the
moves). The platform is indifferent — layout is simply yours to own.

**BRIDGED for the window-resize case** (experiment 4). `WM_SIZE` → two
signals (`w`, `h`) written inside `batch` → one layout effect that
`MoveWindow`s a sidebar, content, and a bottom-pinned status per resize. The
batch matters: width and height are two writes, and without it the layout
would run twice per `WM_SIZE`. Verified one layout run per resize at three
window sizes. Content-driven sizing (measure text, grow the control) remains
unbuilt but is the same shape: the measuring effect is just another effect.

### 5.4 Identity in the dependency graph (implementation note)

The reactive graph is cyclic by construction: nodes hold observer lists,
observers hold source lists, closures capture nodes. Any structural
equality on nodes (F# record `=`) recurses forever. Node identity must be
pointer identity — `objAddr a = objAddr b` here, `===` in JS. Solid gets
this for free from JS object semantics; in a language with structural
equality it is an easy first bug.

### 5.5 Threading is a non-issue, by fiat

All of the above assumes everything happens on the UI thread, which Win32
itself enforces (`SendMessage` from another thread blocks and marshals;
control state is thread-affine). A reactive layer that wants background
work needs exactly one primitive: marshal `set` onto the UI thread
(`PostMessage` + a handler that performs the write). Signals never need
locks because the graph is only ever touched from the message loop.

## 6. The shape that works

Distilled rules from the working demos:

1. **One effect per control.** Resist aggregating; the whole point is that
   the OS repaints per control.
2. **Real controls for widgets; damage + pull-paint for drawn surfaces.**
   Don't custom-draw what a control already is; don't make a control of
   every drawn rectangle.
3. **Effects never draw.** They `SetWindowText`/`SendMessage`/
   `InvalidateRect`. Drawing happens only in `WM_PAINT`, reading current
   values. The OS will coalesce.
4. **Uncontrolled inputs, signal mirrors, echo guards.** Notification
   handlers write signals; programmatic writes to EDITs go through a
   self-write guard.
5. **Create once, toggle visibility — with the hide/erase/show dance** when
   anything overlaps a group box or other interior-transparent control.
6. **Keep HWNDs stable.** Focus, caret, selection, and scroll state all live
   in the HWND; reactivity that recreates windows fights the platform.
7. **The message loop is the scheduler.** Effects settle synchronously
   inside the handler; pixels flush at queue idle. Nothing else is needed.

## 7. Scorecard

| Solid concept | Win32 counterpart | Fit |
|---|---|---|
| Retained node w/ identity | HWND | exact |
| Effect mutating a node | `SetWindowText` / `SendMessage` setters | exact |
| Event delegation | parent-routed `WM_COMMAND`/`WM_HSCROLL` | exact (two dispatch keys: id vs hwnd) |
| Synchronous propagation | single-threaded message loop | exact |
| Memo (stale-mark + lazy pull + coalesce) | `InvalidateRect` + coalesced `WM_PAINT` | exact, structurally |
| Render batching | update-region accumulation | free from the OS |
| No-echo programmatic writes | only some setters; EDIT echoes `EN_CHANGE` | **solved**: `selfWrite` provenance guard (exp 1) |
| Per-node render effects | per-window `WM_PAINT` | partial — child-HWND-per-element or accept region granularity (coalescing verified, exp 6) |
| `<Show>` / mount-unmount | `ShowWindow` + hide/erase/show sequence | workaround |
| Owner tree / disposal | `dispose()` + `destroyCtrl`, paired manually | **bridged** (exp 2); auto-dispose on `WM_NCDESTROY` still open |
| `<For>` keyed reconciliation | prefix/suffix-trim reconciler + selection-by-key | **built** (exp 3); minimal edits measured |
| Automatic layout | `WM_SIZE` signal → batched layout effect | **bridged** for resize (exp 4); content-driven sizing open |
| Format-as-you-type (self-rewrite) | guard + `EM_GETSEL`/`EM_SETSEL` caret restore | **built** (exp 5); depends on the echo guard |

The headline is the top half of that table. The reactive core itself —
signals, memos, dependency reconciliation, batching — required **zero**
adaptation to Win32; it is the identical algorithm Solid runs against the
DOM. The binding layer is where the platform shows through, and even there
most of Win32's "legacy" machinery (damage regions, paint coalescing,
notification routing, pull-based coloring) turns out to be the same
push-pull architecture, already built into the OS, waiting to be driven by
a dependency graph instead of by hand.

---

# Part II — Experiment log

Every experiment below ran as a compiled PE32 under wine on a headless X
display, driven by synthetic input, with results captured as console traces
(the exes are console-subsystem, so each experiment logs a one-character
alphabet to stdout) and screenshots. Sources: `examples/win32/exp_*.fs`.
Framework changes they exercised: `dispose` in reactive.fs; `selfWrite`
guard, `WM_SIZE` routing, `destroyCtrl`, `moveCtrl`, `editCaret`/
`editSetCaret` in win32ui.fs; `DestroyWindow`/`GetFocus` imports.

## Experiment 1 — the EN_CHANGE echo

**1a. Negative control** (`exp_echo.fs` against the unguarded framework). A
bidirectional C↔F converter with no protection anywhere: each EDIT's
handler writes the opposite EDIT. Typing a single `3` into Celsius
destroyed itself in one synchronous cascade — 3→F=37, echo→C=2, →F=35,
→C=1, →F=33, →C=0, →F=32 — settling at the integer-truncation fixed point
**C=0, F=32** before the keystroke's message handling even returned. Two
incidental findings: (i) the cascade *terminates* only because wine's EDIT
does not re-echo when `WM_SETTEXT` sets byte-identical text — on a host
without that mercy the same code recurses until stack exhaustion; (ii) the
user-visible failure is total: the field you are typing into is overwritten
mid-keystroke.

**1b. Synchrony probe** (`exp_guardprobe.fs`). A button handler logs `B`,
`[`, then `setInt edit 42`, then `]`, `.`; the edit's EN_CHANGE handler logs
`E`. Three possible traces distinguish the mechanism: `B[E].` = echo
delivered synchronously and the guard failed; `B[].E` = echo *posted*
(asynchronous — a bracket guard would be useless); `B[].` = synchronous and
intercepted. **Observed: `B[].`** — EN_CHANGE arrives via `SendMessage`
nested inside `SetWindowText`, and the counter bracket catches it with
certainty. This is the load-bearing fact for the whole design: provenance
can be a single global counter precisely because nothing can interleave.

**1c. Guarded run** (same `exp_echo.fs`, rebuilt with the guard). Typing
`3`: C=3, F=37 — one conversion, no cascade. Typing the lossy case `37`:
C=37, F=98, and C *remains* 37 even though 98 °F parses back to 36 °C —
the echo that would have delivered the corrupting 36 was dropped at the
dispatcher. The shipped `demo_temp.fs` now contains no guard code at all.

**Conclusion.** The echo problem is fully solved by write provenance at the
binding layer (~6 lines); `batch` cannot solve it (wrong layer — see §4.1);
equality short-circuits cannot solve it (lossy round-trips produce genuinely
different values). One stale-window lesson for experimenters: negative-
control and fixed exes with the same window title will cross-contaminate
`xdotool search` — kill everything between runs.

## Experiment 2 — disposal and the dead-HWND leak

`exp_dispose.fs`: one signal, two labels, two effects (log `A` and `L` per
run). "Destroy" disposes effect A then destroys both labels — effect L is
deliberately leaked. Trace:

```
AL          initial runs (createEffect runs eagerly)
T AL ×3     each tick runs both
D           dispose(effA); DestroyWindow both labels
T L ×2      A never runs again; L still runs, writing to a dead HWND
```

`dispose` (cleanNode + neutralize + state reset so a queued pending entry is
skipped) works exactly as intended, and the leak it prevents is real and
visible: the undisposed effect keeps executing forever on every write to a
signal it reads. `SetWindowText` to the destroyed HWND fails silently — the
leak costs CPU and correctness-by-luck, not a crash, which is precisely why
it would go unnoticed in a bigger app. Confirms §5.1: manual
dispose/destroy pairing is workable; the missing piece is only the
*automatic* hook (subclassing or an HWND-keyed ownership registry).

## Experiment 3 — keyed LISTBOX reconciliation

`exp_list.fs`: list state as a linked list of int keys + a version signal
(scalar-signal core → data outside, notification through the graph). The
reconcile effect trims common prefix and suffix, deletes/inserts only the
middle, and restores selection **by key**, logging `R ops=<edits>
sel=<index>`. Scenario: select "Cherry" (index 2), then head-insert,
remove-second, append. Trace:

```
R ops=5 sel=-     initial populate (5 inserts)
R ops=1 sel=3     insert Apricot@0 — one edit; Cherry now index 3, still selected
R ops=1 sel=2     remove 2nd — one edit; Cherry index 2, still selected
R ops=1 sel=2     append Fig — one edit; selection untouched
```

Each mutation cost exactly one listbox message (repopulation would cost
~11), and the *item* stayed selected across index shifts — which it would
not have even with minimal edits, because `LB_GETCURSEL` is positional; the
reconciler must capture the selected key before editing and re-find it
after. Confirms §5.2 and fills it: `<For>` over a Win32 list control is an
imperative diff, and it is about 60 lines.

## Experiment 4 — reactive layout from WM_SIZE

`exp_layout.fs`: `WM_SIZE` → `batch(set w; set h)` → one effect that
`MoveWindow`s a sidebar (full height), a content edit (full width), and a
bottom-pinned status label that displays the live dimensions. Log: `Y<w>x<h>`
per layout run. Observed across three programmatic resizes: **exactly one
layout run per WM_SIZE** (`Y492x266`, `Y700x420`, `Y380x240`) — the batch
collapsed the two signal writes; without it every resize would lay out
twice. Screenshots confirm correct reflow at both extremes.

Environment finding worth recording: under wine on a bare Xvfb (no window
manager), resizing the X window does **not** reach the app as `WM_SIZE` —
wine only translates the resize once a WM (here marco) mediates it. GUI
test rigs need a WM running or resize paths silently test nothing.

## Experiment 5 — format-as-you-type with caret preservation

`exp_caret.fs`: the EDIT's own EN_CHANGE handler rewrites the *same*
control — digits regrouped with thousands separators — restoring the caret
at its previous distance-from-end via `EM_GETSEL`/`EM_SETSEL` around the
guarded write. This is the "self-rewrite" case flagged in §4.1 as the hard
cousin of the echo problem, and it *depends* on the guard: without it the
rewrite re-enters the formatter.

Verification is logical rather than visual: `SetWindowText` resets the
caret to 0, so if restoration failed, subsequent keystrokes would land at
the start and scramble the number. Typing `1234567` produced `1,234,567`
(order preserved through six rewrites), then Home + `98` produced
`981,234,567` — insertion at the *preserved* front position followed by
regrouping. A lost caret would have produced `123,456,798`. Both checks
passed. Distance-from-end is the right invariant for this formatter because
separators are inserted to the caret's left; a general rich formatter would
map positions through the edit script instead.

## Experiment 6 — OS paint coalescing

`exp_paint.fs`: the paint callback increments and logs `P<n>`; one button
issues 2 `InvalidateRect`s per click, another issues 10. Observed: `P1`
(initial show), then exactly **+1 per click** for all five clicks — 26
invalidations total produced 5 paints. Direct confirmation of §2/§3.4: the
update region accumulates and `WM_PAINT` is generated once at queue idle,
so effects can damage with abandon; the OS is the render batcher.

## Experiment 7 — framework batch vs naked writes

`exp_batch.fs`: one effect reads two signals (`a + b` into a label, logging
`E<n>`). Clicking "2 sets" (unbatched) vs "batched":

```
u → E2 E3     unbatched: two writes, two effect runs
u → E4 E5
b → E6        batched: two writes, ONE effect run
b → E7
```

Together with experiment 6 this empirically separates the two batching
layers the analysis distinguishes: `batch` deduplicates *computations*
(here: a redundant `SetWindowText` and effect body), the OS deduplicates
*pixels*. Neither subsumes the other, and neither has anything to do with
the echo problem (experiment 1), which is a provenance question.

## What the experiments changed in the verdict

Part I ended with four genuine gaps. After building against them: the echo
gap **closes completely** with six lines of provenance bookkeeping; disposal
and lists turn out to be **small library code** (a `dispose` primitive and a
~60-line reconciler), not platform fights; layout is **routine effect
plumbing** for the resize case. The only items still standing are
quality-of-life automation (auto-dispose on `WM_NCDESTROY`, content-driven
measurement) — bookkeeping, not impedance. The revised conclusion is
stronger than Part I's: nothing in Win32's model *resists* fine-grained
reactivity; the platform's event routing, damage accumulation, and message
loop do most of the framework's job, and the entire adaptation layer this
project needed — guard, dispose, reconciler, layout effect — totals well
under two hundred lines.
