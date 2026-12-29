# Native F# applications and recursive graphics

## Develop inside Desktop Home

Open **Development** for F# or **C Development** for a Podman cross-build.
Ctrl+S saves the source, F6 builds, and F5 rebuilds and runs it in a new
ring-3 process. Neither compiler output nor imported ELF files get kernel
trust. The workspaces are separate: only `projects/development-c` is sent to
the [System Linux SDK](../tools/rbt-posix-sdk/README.md).

Build the F# toolchain with `bash user/development/build.sh OUTDIR`. Pass
`OUTDIR/coreclr-host.elf` and `OUTDIR/rbtc.rpk1` as the `opt/fsc/dotnet-app`
and `opt/fsc/dotnet-app-pkg` firmware files, with `opt/fsc/dotnet-app-title`
set to `rbtc`. This uses the .NET payload slot instead of launching a .NET app.

For persistence, make a **new** disk with
`python3 scripts/storage/root_disk.py workspace.img EMPTY_DIR --mib 512`,
attach it as an NVMe disk, and pass `-fw_cfg name=opt/fsc/development-jfs,string=1`.
Without this flag the editor uses temporary storage. If the requested volume
cannot mount, the project won't open. To boot straight into the editor use
`-fw_cfg name=opt/rbt-os/desktop-home,string=1 -fw_cfg name=opt/fsc/start-profile,string=development`
(or `development-c`).

## Build a window independently

Use `tools/build/b path native-window --app-from user/apps/signal.txt` to compile Signal. To boot it, run `tools/build/b path efi --files-from os/files_desktop.txt --app-from user/apps/signal.txt`. Switching the manifest relinks the EFI with a different app object, reusing the kernel and compositor. Only link trusted sources. This is not a runtime loader.

Boot with `-fw_cfg name=opt/rbt-os/native-window,string=software` or use `string=gpu` with a VirGL device. `-fw_cfg name=opt/fsc/render-depth,string=2` adds another desktop around the app. Space or click toggles Signal; Escape closes it. The default `user/apps/depth.txt` app needs no device grant.

`Actor.create ()` calls `Window.run start`. `start` receives a bound `GraphicsCaps.Startup` and returns event and paint callbacks. Its window can request a repaint or close. The optional GPU accepts one complete solid batch per paint; if unavailable or the batch does not fit, paint on the canvas instead. A normal app never receives the display, physical input devices, or a window factory. The adapter owns the actual endpoint tickets and image lifetimes.

## Text input and IME

A widget requests **text**, not a keyboard device or a particular conversion engine. In the native [Write app](../user/apps/Write.fs), Wisp owns the editable document and reports the active text target and caret rectangle in window coordinates. The [window input adapter](../services/graphics/NativeInput.fs) owns focus and source selection. US and Russian are keyboard layouts. Japanese romaji and Simplified or Traditional Chinese pinyin add a composition engine.

1. A focused text target receives a session. The adapter routes normalized text keys to the [IME actor](../user/compositor/ImeActor.fs), not a global stream of physical key events. Its [private protocol](../user/compositor/ImeWire.fs) does not pass document contents, window IDs or heap pointers.
2. The widget inserts **committed** text and displays **preedit** separately, with an active range inside the provisional text. Both can arrive together: after confirming `今日は` in `今日は天気がいいです`, only `天気がいいです` remains editable as preedit. Do not insert that suffix into the document twice.
3. The provider requests the Wisp candidate panel separately. The [window transport](../lib/graphics/WindowTransport.fs) binds it to the surface, session lease and caret. The compositor positions it near the edit, not in the app's layout. The app gets neither a general popup-placement grant nor another client's candidates. Losing focus invalidates the session.

The same portable F# language code serves Linux Wayland and RBT-OS. The sibling `rbt-lang` library owns lexical data, morphology, segmentation, ranking, prediction and written-text analysis. `rbt-ime` owns interactive composition, edits, selection and confirmation. Language data packs are generated offline; no Python worker is needed for typing. The learning app can use the written-text analyzer without a window or IME.

**Try it:** build the [Write manifest](../user/apps/write.txt) with `tools/build/b path efi --files-from os/files_desktop.txt --app-from user/apps/write.txt`. Set `OS_EFI` to the resulting image and run [the KVM input test](../scripts/test_ime.sh). The [QMP checks](../scripts/test_ime_qmp.py) cover `kyo` predictions (`今日`, `京都`), live `kyouhatenkigaiidesu` conversion, clause editing, partial confirmation and focus changes.

## Input method dictionary credits

The Japanese input method uses [JMdict](https://www.edrdg.org/jmdict/j_jmdict.html), a dictionary produced by the [Electronic Dictionary Research and Development Group](https://www.edrdg.org/). The Simplified and Traditional Chinese input methods use [CC-CEDICT](https://cc-cedict.org/).

When redistributing these dictionaries and the contextual model, include `LEXICON-NOTICE.txt` and `MODEL-NOTICE.txt` from `rbt-lang`. They describe data sources, modifications and license terms.

## Application instances

This is an experiment, not a stable application ABI. The unit to share is an immutable **implementation**, not a live instance. Run the same implementation with a fresh heap and a different set of connections. A service can be a library call inside the instance or a port to a separate worker. Knowing its record layout or its numeric slot doesn't supply an endpoint.

## Results on QEMU/KVM

- Linked EFI `98cd73309ec0cd42a79d`: both workers and the replacement reached RVA `0x7d9663` inside `AppProbe_application` starting at `0x7d95fb`. All three retained 1,051,144 live bytes each after collection in 8 MiB heap windows. The 20-column layout had 20,480 rows (digest 3574873); 32 columns had 14,336 (7207245). The restart reproduced the first digest. All matched the .NET reference.
- Two levels of composition passed. A 160×120 client inside a 320×240 parent reached the 1024×768 outer display. Both QMP software scanout and the actual SDL GL window passed RGB region checks. In both runs a subsequent QMP `a` key reached the leaf. Stale surfaces, missing and undersized grants, and cross-lane submissions were rejected. The previous frame reference was released. The existing native compositor test also passed with 600/600 console lines.
- VirGL capset 1, version 1, submitted the draw and completed fenced readback. The old query opcode `0x107` meant detach backing; capability discovery requires `0x108`. Context-zero fence completions on this backend use 32-bit cookies; arbitrary 64-bit cycle counters timed out. The experiment uses one synchronous outstanding operation. No physical GPU, arbitrary shader interface, zero-copy presentation, nested pointer test or throughput claim.

## Capability and shared image experiment

Run `scripts/test_box.sh` on a KVM host with the sibling renderer checkout, or supply `OS_KVM_BOX` pointing to an already packaged blend image. `OS_KVM_BOX_WASM` optionally adds the scalar `wasm.fold` sample. Boot media is trusted compiler output, **not** an upload interface for arbitrary native code.

The caller gets a root environment, not the names of globally reachable servers. It can enumerate services, resolve `modules`, and discover method names, numeric IDs and argument/result kinds. A registry can offer `load` (an image grant for local calls) or `open` (an object). Passing an idle client connection moves the route to the recipient. Returning a wrapper instead keeps calls at the wrapper; its caller cannot query through it to the original object. The restricted environment omits storage and exposes only `open` for the renderer.

A connection has one synchronous call or one group of up to seven pipelined sends. A send can target an earlier answer before the client receives it. Waiting for one scalar answer finishes the entire group. Cancelling any live ticket discards the group and acknowledges cleanup without undoing calls. A stale ticket cannot cancel a later group. Disconnecting also drops temporary objects. A failed send propagates its error to dependent calls. This is not a general asynchronous scheduler: independent groups, callbacks and transferring promises across connections are not supported.

Scalars travel in the ring. Larger data travels by frozen, reference-counted grants; input bytes are borrowed during a call. Release returned buffers, images and remote references when finished. Closing the root closes the connection. There is no distributed garbage collection or general managed-code loader.

Run `bash scripts/test_caps.sh` for a freestanding C caller with no collector. It uses the same environment and method discovery as Dinah. The C ABI returns full 64-bit words and separate status codes.

To use a native C provider instead of F# or translated Wasm, run `bash user/boxes/build-c.sh blend.rbx user/wasm/blend.c blend` with GCC and GNU binutils on x86-64. Pass the result as `OS_KVM_BOX` or `RENDER_BOX`, or replace `blend.rbx` in the caller's unit directory. This is a trusted scalar leaf taking and returning an unsigned 64-bit word. The packer rejects writable state and non-relative relocations; it does not prove purity or user process machine code.

For the interactive test, run `scripts/test_render_probe.sh` with `GL=0`, a pinned EFI and `RENDER_BOX` set to either the F# blend image or `wasm-blend.rbx` from `user/wasm/test.sh`. The leaf loads `rbt.renderer` through its supplied environment, disconnects from the registry and uses the image when **Tint** is clicked. Without `RENDER_BOX` the software probe uses the built-in blend function.

## Portable F# library

`../rbt-compiler/stdlib/Rbt.Stdlib.fsproj` contains ordinary F# without platform imports. The browser bridge references the project; the OS selects `BitConverter.fs` in `os/files.txt` before compiling to RBT relocatable objects (`.rbo`). `osimg` links those objects into the boot image. Neither host needs a compiler-recognized stdlib name. This is static inclusion, not a runtime grant or a separately mapped managed library.

`bash tools/managed-rbo/run.sh` separately compiles an app, a library using the same `BitConverter.fs`, and two implementations of its imported policy. Root provisioning stores those four objects, the collector and entry stubs separately. The guest links the six trusted x64 objects and runs two private moving heaps with different policy bindings. This experiment uses preassigned function and literal ranges, not arbitrary managed `.rbo` files. Code and the function table are shared; permanent heap literals are copied into each heap.

Provision a fresh test image when the publication ABI changes. The guest rejects libraries with an incompatible export slot before running their initializers. The desktop can still start, but `pair-save` and `pair-restore` require a successful managed call and will flag the old disk.

## Home and delegated desktops

Build the launcher policies with `bash user/home/build.sh "$PWD/.cache/home"`. With a pinned EFI, run `GL=0 HOME_DESKTOP=1 HOME_RBO=$PWD/.cache/home/home.rbo bash scripts/test_render_probe.sh`. Click **Apps**, type part of a name and press Enter, or click a row. Home can launch the same desktop inside a window. Closing that window closes its display lanes and waits for descendants to exit. `DIRECT_EDITOR=1` instead of `HOME_DESKTOP=1` boots directly into the editor. A rejected desktop image also starts the editor, without a document grant. Test this by setting `HOME_RECOVERY=1` and pointing `HOME_RBO` at a nonempty file of invalid data.

The native desktop uses the `rbt-composit` Wisp panel, window decorations and desktop server with OS surface grants instead of Wayland clients. **Super+E** opens the launcher; **Super+1…4** switches workspaces and adding Shift takes the focused window along. **Monitor children** shows only this desktop's child page and dispatch counts.

`user/home/build.sh` builds two launcher policies and `Composit.rbo`. Keep the package next to `home.rbo` or set `COMPOSIT_RBO` to its path. The launcher chooses menu actions and preferred window origins. The desktop package runs stacking, focus, workspaces and the retained Wisp shell in a private moving heap. The host supplies surface transport, frame composition, decorations and launch services. Without a filesystem, nested desktops share the linked image. With a root provider, each desktop requests its package from its own installation. Only provision trusted native code.

For a cross-host comparison, run `python3 ../rbt-composit/tests/desktop_reference.py /path/to/Rbt.Composit.dll "$PWD/.cache/wayland"` with a new output directory. Set `WAYLAND_REFERENCE=$PWD/.cache/wayland` on the standalone `HOME_DESKTOP=1` probe above. It compares the focus and workspace sequence and selected Motif pixels, not the different client contents or clocks.

Each Home can inspect and switch its own editor, Lights and image bindings for **future** launches. A scratch binding omits the store. A document binding requests access; the provider can still deny it. Cloning the editor creates a fresh scratch installation, not a copy of the grant or open document. The clone entry persists on a disk-backed Home; its edits do not. This bounded experiment allows one live instance per entry and two further desktop levels. Each level has its own catalog and private stores. Only the initial catalog can receive the provisioned document.

## Filesystem-free desktop on a persistent disk

Provision a **new** image with `bash scripts/build_root_env.sh "$PWD/root.img"`. Keep it private: the root module provider trusts the native code on it. With a pinned EFI, set `GL=0`, `ROOT_DISK=$PWD/root.img` and a common `WORKDIR` for the screenshots. Run `ROOT_CASE=pair-save bash scripts/test_render_probe.sh`, then repeat with `pair-restore`. Each invocation boots a new VM. Never attach the disk to concurrent writers.

- `pair-save`, `pair-restore`: Dinah's Wisp settings and count persist. The F# window starts fresh. Both use the same renderer; only the F# loader substitutes the accent. A running client keeps its prior code across the change.
- `apps-save`, `apps-memory`, `apps-restore`, `apps-revoke`, `apps-denied`: edit image layers, PDF view, a granted document and Wasm Lights. Memory-only edits must not overwrite disk state. Revocation persists; the editor gets scratch space instead. Supply `PDF_PACK` as for the native desktop.
- `web-save`, `web-memory`, `web-restore`: supply `BROWSER_IMAGE` for local execution, or start a fresh browser producer and set `BROWSER_SOCKET` for each boot as below. Only the tile position persists.
- `home-save`, `home-restore`, `home-revoke`, `home-denied`: persist the editor, clone and binding choice, then revoke the document and verify the denial survives restart.
- `home-life-save`, `home-life-restore`: use a separate fresh disk. Change the nested catalog, reboot, repeatedly close the inner desktop with its editor still running, and check the depth and child limits and the outer editor.
- `home-swap`, `home-rollback`, `home-default`: start from a fresh disk. Inspect a nested desktop, replace the outer policy with Studio, check that the inner desktop retains its policy, reboot and roll back. The final boot copies a document, revokes the original and opens the independent copy.

Use a fresh image to repeat a sequence. The provider stores flat objects on JFS; application grants impose their own size limits. Applications receive service connections, not directory access. The document grant is a versioned provider decision for one document, not a saved process handle or an automatically restored session.

## Browsing from Home

Use the browser's `rbt-os-browser` sources for the document snapshot and
`rbt-media-c` for the C worker. The tested snapshot uses `rbt-compiler`
`6259c298` and `rbt-html-engine` `681ecd75` as the browser build's
`RbtCompilerDir` and `RbtHtmlEngineDir`. These are snapshot inputs, not
the OS compiler pin. Set `BROWSER_BIN` to the resulting Debug `net10.0`
directory if it isn't in `../browser/app/bin`.

On an Intel KVM host with QEMU, OVMF, FFmpeg, Pillow and a pinned EFI:

> Note: the legacy C ELF browser wrapper (`user/browser/http/`, `user/browser/client.c`, `user/browser/live.h`, `user/browser/navigation.h`, `user/browser/resources.h`, `user/browser/EngineImage.fs`, `user/browser/EngineElf.fs`, `user/browser/guest.sh`) has been removed ahead of the pure-F# BLV4 `.snap` loader and `devbir1` HTTP cutover. `os/web_tls.fs` (`rbt-tls` + pure-F# DER/X.509 + `rbt-crypto`) and `os/web_host.fs` remain in place.

```sh
export WORKDIR=$(mktemp -d)
bash scripts/test_browser_live.sh certs "$WORKDIR"
export MEDIA_IMAGE=$WORKDIR/worker.elf
bash user/media/build.sh ../browser/media "$MEDIA_IMAGE"
bash user/home/build.sh "$WORKDIR"
OS_EFI=$(tools/build/b path efi) HOME_RBO=$WORKDIR/home.rbo \
  BROWSER_CA_BUNDLE=$WORKDIR/ca.pem BROWSER_STORAGE=1 bash scripts/test_browser_live.sh
```

The test starts private DNS and HTTP(S) origins in network and mount
namespaces. The fixture CA is passed explicitly via `opt/fsc/browser-ca` for
those origins only; no trust anchors are compiled into the guest image. For
public sites pass a trusted PEM bundle via `BROWSER_CA_BUNDLE`. The guest uses
IPv4, HTTP/1.1, and native `rbt-tls` (TLS 1.2/1.3) backed by `rbt-crypto`.
It isn't a general compatibility or security test.
Live pages have no JavaScript compiler. Downloaded scripts and modules are
rejected; only packaged documents can use ahead-of-time compiled scripts.

Ctrl+L edits the URL, Ctrl+T opens a tab, Ctrl+W closes it and Escape
interrupts a blocked request. Ctrl+S saves the response to a delegated
download slot. Private Browser has neither that slot nor URL persistence.
Image and playback sessions use separate decoder address spaces. Compressed
data and decoded frames cross via grants; software painting and PCM output
still copy data. The live test checks muted playback; the unmute gesture
requires a script-capable image.

## Packaged tile and serial display-list tests

The legacy `user/browser/guest.sh` ELF packer has been removed; the host-producer alternative remains below.

With the sibling browser's Debug app and engine snapshot built, start `python3 user/browser/serve.py /tmp/rbt-browser.sock`. In another terminal, run `GL=0 BROWSER_SOCKET=/tmp/rbt-browser.sock bash scripts/test_render_probe.sh` with a pinned EFI. Use a private directory for the socket on shared systems.

The browser VM runs **on the host**. Set `BROWSER_BIN` on the server to select another Debug output directory. The guest uses the browser shell's key map to send printable ASCII through a dedicated second serial port and paints the resulting `VmWire` display lists into its own window. Space and uppercase R toggle the tile. S toggles a translucent overlay. The retained renderer accepts solid colors and integer rectangles, repairs the changed region of each backing buffer, and rejects unsupported frames.

Set `WISP_UNIT` as well to run the Dinah checkbox beside the browser. The probe switches focus between windows, checks that Space changes only the focused client, then closes the browser and exercises the surviving checkbox.

## Native desktop and Dinah

Build the Dinah unit with `sh user/dinah/build.sh .cache/unit`. Run `GL=0 WISP_UNIT=$PWD/.cache/unit bash scripts/test_render_probe.sh` with a pinned EFI for a dedicated desktop. The Dinah client discovers `wisp` and controls a checkbox using `show` and `next`. Only the F# provider holds a compositor port. The probe clicks the box, toggles it back with Space and exits with Escape. The headless run gets no display authority.

With a pinned EFI, run `GL=0 NATIVE_APPS=1 bash scripts/test_render_probe.sh`. This opens four independent native clients. Draw on the image, press M to dither it to monochrome through the C-to-Wasm filter, and press Z/Y to undo/redo. Turn PDF pages with Left/Right and fit width with 0, or edit the F# scratch buffer with Ctrl+Z undo. In Wasm Lights, click a tile or press Space to toggle lights, Z to undo and R to reset. Edits are in memory. These are ports of application features, not the complete desktop executables.

`bash scripts/test_widget_guest.sh` compares the Dinah client's pixels with the Wisp checkbox painter. The caller controls animation progress. `bash tools/managed-rbo/scene.sh` exercises a different boundary: a Dinah VM calling a managed F# drawing library locally through opaque handles. Build a guest unit with `bash tools/managed-rbo/scene.sh --guest NEWDIR` and pass its absolute path as `OS_KVM_DINAH` to `scripts/os_kvm.sh`. The drawing library retains no Dinah callbacks.

The viewer uses pages 10, 16 and 17 of *The Jungle* (1920), rendered on the host by `rbt-pdf/tools/PdfPack`. The command in `Program.fs` generates `PdfPages.fs` and its companion `PdfPages.rbp`. Keep them together. `PDF_PACK` overrides the path to the packed document for a remote VM. The guest resamples the pages; it does not parse a PDF file.

Run `bash scripts/test_dinah.sh` with the sibling Dinah and renderer checkouts, or supply `OS_KVM_DINAH` pointing to the `dinah.elf`, `counters.dnu` and `blend.rbx` produced by `user/dinah/build.sh`. The ring-3 VM reads the compiled unit on stdin. It resolves `modules` from its environment and discovers method signatures by name. `open("counter")` creates a managed F# object in the provider's heap; `load("counter")` is denied. The renderer supports both `open` (another worker) and `load` (a local scalar call in the VM host, not a native pointer in ring 3). Releasing the registry does not release either result.

Dinah's signed 63-bit payload and `status()` are separate: `-1` is a valid result. The unit checks that cached methods continue working across F# collections and more than one table's worth of released handles, then compares both renderer paths before printing `42`.

The box test also runs a translated Wasm component with one private 64 KiB memory and an imported blend operation. It checks both a local implementation and a wrapped remote one, including whether a bounds trap happens before or after the call.

## Running the application without .NET

`harness/probes/app_probe.fs` uses the pinned `rbt-compiler` native frontend and the same static image as the OS. `tools/build/b` runs the compiler and `osimg` on the development machine. There is no CLR, FSI, .NET callback process or browser JIT in the running workload. The .NET differential check runs on the host **after** QEMU exits.

The supervisor creates two fresh application instances and wires each to its own viewport service. The service computes the available content width. The worker parses 8,192 paragraphs drawn from four source lines, computes line breaks, builds a topic index and maintains independent search cursors. Each worker roots its own catalog and forces collection between queries. The caller checks offsets and row spans, retires one instance, continues searching on the other, launches a replacement and checks both cursor reset and stale-channel rejection. The host recomputes the full layout digest at both widths and after restart. This exercises a large live graph, **not** a large library dependency graph.

A matching closure slot can identify a compiler-generated adapter rather than the app itself. Instead, the supervisor supplies an x86-64 test instrument that returns its caller's continuation PC. Each worker samples the same call site inside the application. Only the image-relative offset travels over IPC. The harness checks that it falls in the single application implementation in the linked EFI's `image.map`. The native actors are trusted, in the same address space; private heaps are not hardware isolation.

### Moving an existing split application

1. Keep one source corpus. Start at a deterministic input-to-output boundary, for example document bytes and viewport in, display list out. Compile it under .NET for comparison and under `rbtc --kernel` for execution. Include the app's complete transitive source set, not a CLR assembly or a snapshot containing managed callbacks. Count unsupported lowerings and unresolved runtime imports separately; require a successful native link.
2. Move startup, host APIs and callbacks to explicit adapters. Pass the worker endpoint tickets and plain configuration before publication. Construct mutable objects, subscriptions and caches in the destination heap. Give children narrower or wrapped ports for bytes, fonts, clocks, rendering and windows. No global import resolver, default filesystem or process-wide catalog. Reject application-defined intrinsics and shared mutable statics; the current trusted build does not enforce that policy.
3. Run small allocation-heavy cases before growing the corpus. Budget for header, roots, cleaners and **two** semispaces. The runtime reserves additional space for the literal data it still copies per heap. Keep large documents, fonts and tables out of generated F# literals. Strings, exceptions, generic containers and .NET library calls need actual lowering and runtime coverage, not just successful F# typechecking.
4. Use the existing image first. Separate distribution is a later linker/runtime step: package RX text, read-only constants and GC maps, with private imports, mutable state and heap-local literals. Link once per compatible image set, never patch a shared page per instance. Use context-relative data for co-resident actors; a fixed virtual address for private imports works only across distinct address spaces. Verify that two *different* apps referencing the same package share the same implementation before claiming dynamic library support.

The older `user/components/operator.fsx` experiment accepts one text page with no relocations, data or runtime helpers. It is not a general F# loader. The sibling compiler's `docs/SHARED-CODE-IMAGE.md` is relevant to separating imports from immutable code, but its Linux snapshot mapping and .NET delegates are not the native OS path.

### Reproduction

Run from the composed tree with KVM. The application check uses `image.map` beside the EFI. The 2D control uses pinned QEMU. For VirGL the pinned build here lacks the GL device, so the test explicitly selects stock QEMU, an isolated Xvfb display and Mesa software GL. This checks the command path, not physical GPU acceleration or performance. The SDL capture checks the visible window instead of assuming a GL texture is mirrored into QEMU's software screendump.

The `GL=1` run also needs the ring-3 render worker. `GPU_WORKER` must be the absolute path of an ELF that `user/gpu-worker/build.sh` made from the same tree as the EFI. The test passes it as `opt/fsc/gpu-worker` and looks for no other copy. A signed installed desktop is separate: it takes its worker only from its running generation and ignores that file.

```sh
B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_app_probe.sh
GL=0 B_PINS='efi qemu nonative' tools/build/b run bash scripts/test_render_probe.sh
export GPU_WORKER=$PWD/.cache/gpu-worker.elf
bash user/gpu-worker/build.sh "$GPU_WORKER"
GL=1 GL_DISPLAY=sdl,gl=on QEMU_BIN=/usr/bin/qemu-system-x86_64 \
  B_PINS='efi nonative' tools/build/b run bash scripts/test_render_probe.sh
```

## Display and rendering are different grants

The root display worker owns VirtIO queues and scanout. A child compositor receives only a parent window port and its own client lanes. Both run `gpuRun` in `services/graphics/gpu_comp.fs`: the same surface ownership, configure serials, retained frames, focus, hit testing, window decorations and event loop. The child targets a private drawing buffer; its output is an ordinary typed `CompSurfPresent` to the parent. It receives the parent's surface-local events, not a second PS/2 device. Its clients need not know that it is nested. The child gets no display discovery, brightness, capture, native input or GPU submission endpoint. This is a wiring property, not confinement against arbitrary ring-0 code.

The application holds two XRGB buffers. A present grants a separate reference to the receiving process. The application writes again only when it is the sole holder. The parent-facing compositor also rotates snapshots so that the parent never reads a buffer while the child redraws it. The child does not resolve device-global fence numbers. Its parent backing is fixed size in this experiment; there is no claim of a zero-copy or dynamically scaled hierarchy.

A separate render lane carries bounded Render/1 frames with serialized RGIR shaders to a ring-3 render worker. The client encodes the frame. The worker validates it, compiles the shaders and builds the VirGL commands in a session private to that lane; the display driver does not generate the draw. There is no raw path: a client cannot submit VirGL commands or name a device resource. A frame completes as an explicit pixel readback or an opaque GPU image. The app presents that output through the child, not directly to scanout. The CPU depth reference draws two intersecting triangles in opposite orders; the VirGL workload draws a **different**, single triangle. The CPU reference is not evidence of GPU depth testing.

For general 3D, extend this seam with per-connection resource slots and generations, typed create/upload/draw and present operations, explicit byte ranges and formats, and completion and release events. Keep GPU virtual addresses, page tables and native commands inside the driver. Delegate a read-only completed image plus an acquire fence to a compositor; return a release fence before reuse. A nested compositor can pass that grant onward or compose into a new texture. Avoid CPU readback when producer and consumer share a device; keep an explicit copy path for other devices. Bound in-flight buffers and retire outstanding DMA before recycling pages after client death.
