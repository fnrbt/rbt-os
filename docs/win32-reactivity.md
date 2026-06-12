# Win32 and fine-grained reactivity: an experience report

This documents what we learned building a SolidJS-style reactive core
(`examples/win32/reactive.fs`) and wiring it to raw Win32 controls
(`examples/win32/win32ui.fs`), validated against the 7GUIs tasks
(`demo_counter.fs`, `demo_temp.fs`, `demo_timer.fs`) and a Control Spy-style
widget gallery (`demo_widgets.fs`). Everything below was hit in practice; none
of it is speculative.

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

### 5.2 Lists live *inside* controls and need imperative reconciliation

Solid's `<For>` keyed-reconciles child nodes against an array. Win32's list
surfaces (LISTBOX, COMBOBOX, ListView) hold their items internally, mutated
via messages (`LB_ADDSTRING`, `LB_DELETESTRING`, `LB_INSERTSTRING`). The
items are not HWNDs; there is nothing for per-item effects to bind to. A
reactive list therefore needs a reconciler effect: diff the new array
against a shadow copy and emit minimal insert/delete messages — preserving
selection and scroll, which wholesale repopulation destroys. We did not
build this (gallery lists are static); it is the second-largest missing
piece. (For big data, LVS_OWNERDATA virtual lists invert control — the
control pulls item text on demand — which again fits the damage/pull model
nicely: data change → `ListView_RedrawItems`.)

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
| No-echo programmatic writes | only some setters; EDIT echoes `EN_CHANGE` | **mismatch — guard needed** |
| Per-node render effects | per-window `WM_PAINT` | partial — child-HWND-per-element or accept region granularity |
| `<Show>` / mount-unmount | `ShowWindow` + hide/erase/show sequence | workaround |
| Owner tree / disposal | window tree + `WM_NCDESTROY` (not bridged here) | **missing — must be built** |
| `<For>` keyed reconciliation | item messages on LISTBOX/ListView | **missing — must be built** |
| Automatic layout | none (`MoveWindow`/`DeferWindowPos`) | absent by design |

The headline is the top half of that table. The reactive core itself —
signals, memos, dependency reconciliation, batching — required **zero**
adaptation to Win32; it is the identical algorithm Solid runs against the
DOM. The binding layer is where the platform shows through, and even there
most of Win32's "legacy" machinery (damage regions, paint coalescing,
notification routing, pull-based coloring) turns out to be the same
push-pull architecture, already built into the OS, waiting to be driven by
a dependency graph instead of by hand.
