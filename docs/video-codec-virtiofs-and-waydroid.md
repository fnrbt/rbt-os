# Zero-Copy `Video/1`, Pure-F# `virtio-fs`, and Hardware-Accelerated Waydroid

Architecture and verification record for three tightly coupled subsystems:
1. **`Video/1`** — a single capability-gated, zero-copy hardware video decode/encode protocol unifying native RBT-OS, `rbt_c`, `rbt_nt`, Component Linux VMs, and Waydroid Android VMs.
2. **Pure-F# `virtio-fs`** — a loadable modern VirtIO 1.2 (`0x105A`) guest driver exposing `Vfs/1` paired with a capability-jailed pure-F# `vhost-user-fs` host daemon.
3. **Hardware-accelerated Waydroid** — Android 13 running inside a Component Linux VM over `VirGL -> common IR -> VirGL` on real Intel i915 hardware with bounded per-VM GPU quotas and x86_64-native FOSS apps.

> **Architectural context:** Every VM and media seam below is capability-gated fail-closed inside the OS and hypervisor (no ambient vsock ports, no cross-VM GPU resource IDs, no raw pixel readback without explicit grant, and single-directory jailed `virtio-fs`). See [Pushing the Capability Model Deep into the OS](trusted-code-and-loading.md#6-pushing-the-capability-model-deep-into-the-os-itself).

---

## 1. Zero-Copy `Video/1` Hardware Codec Capability

### Protocol & Capability Model (`Video.protocol.fs`, `VideoBroker.fs`)
`Video/1` follows standard RBT-OS `[<Protocol>]` / `Wire` / `SharedBuffer` design rules:
- **Wiring-time `VideoGrant`:** authority (`Directions` Decode/Encode, `Codecs` bitmask for H.264/HEVC/VP9/AV1, `MaxWidth`/`MaxHeight`, `MaxSurfaces`, `MaxBitstreamBytes`, `AllowCpuReadback`, `AllowStatelessSlice`) is assigned strictly at channel wiring time and **never** deserialized from client requests.
- **Off-heap bitstreams & opaque VRAM leases:** compressed bitstreams travel exclusively in off-heap `SharedBuffer` grants; decoded frames and encode inputs travel exclusively as opaque **`GpuImage`** VRAM leases (`LeaseId`, `Generation`, `SessionId`, `SurfaceSlot`, `Width`/`Height`, `PixelFormat` `NV12`/`P010`/`RGBA8`/`BGRA8`, `DrmFourcc`, `DrmModifier`, `PtsUs`, `Protected`). CPU pixel readback (`ReadbackFrame`) fails closed (`ReadbackDenied`) unless `AllowCpuReadback = true`.
- **Validated stateless slice decode (`VCS-IR`):** `VcsCreateSurface` / `VcsSubmitPicture` / `VcsExportGpuImage` express DPB reference frames strictly as bounded session-local slot IDs (`0 <= RefSlot < MaxSurfaces`, up to 4 refs), never raw GPU addresses.
- **Hardware backends (`VideoBackend`):** Intel ARL QuickSync (`HostHardware` -> `iHD_drv_video.so` VA-API / `IntelVdenc`), macOS `VideoToolbox`, paravirtual `VirtioVideo` (`hv_vsock` bridge), and software fallback.

### Five Consumers, One Broker

| Consumer | Client Adapter | Transport / Zero-Copy Hand-Off |
| --- | --- | --- |
| **1. Native RBT-OS apps & compositor** | `Video/1` `GpuImage` + `Render/1` | Direct VRAM lease hand-off into compositor scanout or HW H.264 screen recorder (`SubmitEncodeFrame`). |
| **2. C environment (`rbt_c`)** | `VaApi.fs` -> `libva.so.2` | Shares `GpuImage` directly with `librbt_c.so.1` EGL/GLES/Vulkan in the unified single heap. |
| **3. NT environment (`rbt_nt`)** | `Dxva2.fs` -> `dxva2.dll` | Shares `GpuImage` directly with `d3d9.dll` in canonical `rbt_nt.dll` with zero CPU pixel copy. |
| **4. Component Linux VMs** | `virtio_gpu_drv_video.so` (`LIBVA_DRIVER_NAME=virtio_gpu`) | `hv_video_vsock` (`AF_VSOCK` port `5002`, `"RVD1"` framing) + `vaExportSurfaceHandle(VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2)` returning DMABUF FD + modifier directly to Mesa EGL, FFmpeg, mpv, Firefox, Chromium (`vaDeriveImage` fails closed). |
| **5. Waydroid Android VMs** | `libc2_rbt_hal.so` (`c2.rbt.{avc,hevc,vp9,av1}.decoder`, `c2.rbt.avc.encoder`, rank `1` in `media_codecs_c2_rbt.xml`) | Same `hv_video_vsock` port `5002` `"RVD1"` wire protocol + `virtio-gpu` `minigbm_gbm_mesa` `gralloc` NV12 DMABUF surfaces. |

### Unified HW-First + Per-Client `PackageRead` SW Fallback Broker (`VideoSwBroker.fs`, `AppPrivateCodec.fs`)
All clients — native Browser, Media Player, `rbt-video-edit`, Waydroid, `rbt_nt`, and `rbt_c` — speak **one uniform `Video/1` capability**, passing a caller-derived `workerRoot: Launch.Root` on `openSession`:
- **HW-first fast path:** if the hardware backend (Intel ARL `iHD` / `VideoToolbox`) supports `(codec, profile, pixelFormat, direction)`, `VideoSwBroker` routes straight to zero-copy HW `Video/1` with `0` SW workers spawned, attaching a `Launch.schedule` revocation hook to `workerRoot`.
- **Per-client isolated SW fallback (`PackageRead` role 16):** when HW lacks the profile/codec (e.g., AV1 10-bit `P010`, `Opus`) or HW is unavailable/revoked, the broker fetches and SHA-256-verifies the SW codec C-worker (`libdav1d`, `libopus`, etc.) strictly via **`PackageRead` (role 16)** from the active signed `OsGeneration` closure. All clients running the same codec share one immutable read-only `.text` `SharedBuffer` (`ZeroCopyTextHits`), while each client's worker launches inside its **own `workerRoot`** (zero cross-tenant C memory, zero ambient FS/Net/GPU/Window capabilities, only a `RingLink` work channel + RO input / RW output `SharedBuffer`s) and reaps immediately on close or `Launch.Root` revocation (`0` idle workers).
- **App-private exotic codecs (`AppPrivateCodec.fs`):** pro apps such as `rbt-video-edit` can bundle specialized codecs (e.g. Apple `ProRes 422 HQ`, `OpenEXR`, `DNxHR`) inside their own `PackageRead` (role 16) closure and spawn a zero-capability worker via `EnvProcessCpu` (role `23`) + zero-copy `SharedBuffer` without registering with the global `Video/1` broker.

### Standalone `rbt-media` Container & Bitstream Library (`/home/rbt-dev/Dev/rbt-media`)
Pure-F#, zero-copy, zero-BCL container and bitstream foundation targeting both `.NET` (`net10.0`) and freestanding `rbtc --kernel --define ADDR64 --define RBT`:
- **Zero-copy end-to-end (`Slice.fs`, `Pipeline.fs`):** `[<Struct>] BufSlice` over pluggable `BufBacking` (`ByteArray` or RBT-OS `SharedSlab`); scatter-gather `WriteSink` emits container headers and media slices with **0 payload byte copies**.
- **Format coverage:** `Bitstream.fs` (Annex-B <-> AVCC/HVCC, H.264/HEVC/AV1/VP9 headers & config records), `Mp4Demux.fs` (MP4 + `fMP4`, `O(log N)` keyframe seek), `Mp4Mux.fs` (`+faststart` MP4 & streaming `FragmentedMp4Muxer`), `WebmEbml.fs` (WebM/Matroska demux + mux), and `Wav.fs` (RIFF/WAVE `S16LE`/`F32LE`). Unifies `rbt-video-edit`, `CompositorRecorder`, `rbt-browser`, `rbt-sfu`/`rbt-webrtc`, and `rbt-nt` (`mfplat`).

### Hypervisor Security Invariants (`hv_video_vsock.fs`)
- **Fail-closed port allowlist:** `VSOCK_PORT_VIDEO1` (`5002`) is registered on `HvVsock.VsockMux` **only** when the VM holds a non-empty `VideoCapabilityGrant`; without it, guest `OP_REQUEST` receives `OP_RST`.
- **Zero raw pixel bytes on vsock:** `hv_vsock` carries only control packets and compressed bitstreams (max `2 MiB` per frame). Host-to-guest frame completion `MSG_FRAME_READY` is strictly **48 wire bytes** (16B `"RVD1"` header + 32B descriptor referencing the bound `virtioGpuResId`).
- **Per-VM GPU resource ownership:** `MSG_BIND_GPU_SURFACE` validates every `virtioGpuResId` against *that VM's* `hv_gpu` `GpuResourceTable`; foreign, destroyed, or unmapped resource IDs fail closed with `ERR_INVALID_RESOURCE`.
- **Deterministic teardown:** stream `OP_SHUTDOWN`, `OP_RST`, framing errors, or VM capability revocation immediately release all codec sessions and pinned GPU resources.

---

## 2. Pure-F# `virtio-fs` Guest Driver & Jailed `vhost-user-fs` Host Daemon

### Guest Driver (`FuseWire.fs`, `virtio_fs.fs`, `VirtioFsVfs.fs`)
- **Modern VirtIO 1.2 PCI (`0x1AF4:0x105A`):** speaks FUSE 7.31+ over split virtqueues (`q0` hiprio `FORGET`, `q1` request queue) and parses the 40-byte device config (`[0..35]` UTF-8 mount tag, `[36..39]` `num_request_queues`).
- **Zero whole-file GC copies:** reads and writes stream in bounded `<= 64 KiB` chunks (`STREAM_CHUNK_BYTES = 65536`) through pre-allocated off-heap DMA staging buffers behind `IVirtioTransport`.
- **Capability projection (`VirtioFsVfs.fs`):** exposes the mounted share strictly as a standard RBT-OS `Vfs/1` capability root (no ambient path namespace).
- **Loadable driver actor:** packaged as standalone `driver-virtio-fs.rbo` (74,729 B) loaded on demand by `os/driver_loader.fs` when PCI `0x1AF4:0x105A` is present (see [trusted-code-and-loading.md](trusted-code-and-loading.md#8-minimal-bootx64efi-boot-boundary-and-loadable-rbo-hardware-drivers)).

### Jailed Pure-F# Host Daemon (`VhostUserFs.fs`)
- **Zero custom C code:** runs on .NET (`vhost-user-fs`), speaking stock QEMU's `vhost-user` UNIX socket protocol (`SCM_RIGHTS` fd passing, `mmap`'d guest RAM tables, split-virtqueue rings, kick/call `eventfd`s, and `VHOST_USER_PROTOCOL_F_CONFIG`) via libc P/Invoke alone.
- **Strict single-directory jail:** exports **one** explicit `--shared-dir` canonical root with zero ambient host filesystem access:
  - Rejects `..`, `.`, `/`, `\`, `NUL`, and control characters in every path component.
  - Checks every component for symlinks (`ReparsePoint`/`LinkTarget`) and canonical containment against the root; symlink escapes fail closed with `-EACCES`.
  - Optional `--read-only` flag refuses all mutating FUSE ops with `-EROFS`.
  - Enforces bounded I/O (`<= 64 KiB`), descriptor-chain cycle protection, and bounded node/handle tables.

### Pure-F# In-Guest Dinah + `Video/1` + `Mp4Mux` + `virtio-fs` Recorder (`dinah-video1-recorder`)
Replaces external QMP/VNC screen capture with a 100% pure-F#, zero-BCL (`rbtc --kernel` clean), capability-scoped in-guest recording pipeline:
1. Start the jailed `vhost-user-fs` daemon exporting a dedicated host capture directory (e.g. `tag=rbt_demo_rec` / `rbtfs` attached via QEMU `vhost-user-fs-pci` + `memory-backend-memfd,share=on`).
2. **`DinahDemoScript.fs`** executes native Dinah demo commands (`demo-record-start`, `demo-record-stop`, `demo-launch`, `demo-wait`, `demo-click`, `demo-type`, `demo-revoke`) strictly through injected `Video/1`, `Vfs/1`, `AppManager/1`, and `Composit` capabilities — zero QMP, zero VNC, zero Python, failing closed if any capability is missing or revoked mid-run.
3. **`CompositorRecorder.fs` + `Mp4Mux.fs`** feed zero-copy compositor `GpuImage` leases into `Video/1` H.264 encode, stage compressed AVCC packets in off-heap `EnvBuf` cleaners (zero GC bloat, zero leaks on revocation), mux a valid `+faststart` MP4, and write it directly out across `virtio-fs` (`Vfs/1`) onto the host share.

---

## 3. Hardware-Accelerated Waydroid (`VirGL -> IR -> VirGL`)

Waydroid (Android 13 `x86_64`) runs inside a Component Linux VM with hardware-accelerated 3D rendering delegated through RBT-OS's `hv_gpu` / `VirglWorker` pipeline:

- **Validated translation pipeline (`VirGL -> common IR -> VirGL`):** the Android guest's Mesa `virgl` driver submits VirGL command streams (`renderD128`) to the isolated `VirglWorker`, which validates every resource, swizzle, shader, and blit box, translates through RBT-OS's common GPU IR, and submits to the host GPU (verified live on real **Intel i915**).
- **Per-VM resource & memory quotas:** `hv_gpu_virgl.fs` and `VirglWorker` enforce bounded quotas of **`240` live resources / attachments per context** (`defaultMaxResources = 240`, `RENDER_CACHE_SLOTS = 240`) and **`256 MiB` host memory ceiling** (`vgHostLimit = 256 MiB`, `RENDER_CACHE_MAX_BYTES = 256 MiB`).
- **Android dmabuf & surface semantics:** supports `RGBA8` and opaque `RGBX8` (`134u`, preserving alpha = `255` across blits from translucent `RGBA8`), arbitrary sampler-view swizzles, lower-left `FragCoord` handling, and origin-aligned 1:1 texture copy fast paths.
- **FOSS / x86_64-native app story (zero ARM translation):** staged demo kit validates 6 cryptographically hashed, native `x86_64` APKs covering video, 3D maps, 3D games, and store access without requiring Google Play Services or ARM binary translation:
  - **F-Droid / FOSS apps:** NewPipe (`org.schabi.newpipe`), Organic Maps (`app.organicmaps`, with offline Monaco 3D map), SuperTuxKart (`org.supertuxkart.stk`), Luanti (`net.minetest.minetest`), VLC (`org.videolan.vlc`).
  - **Play-compatible anonymous catalog:** Aurora Store (`com.aurora.store`).

---

## 4. Verification Status

| Component | Status | Verified Evidence |
| --- | --- | --- |
| **Waydroid 3D (`VirGL -> IR -> VirGL` on real Intel i915)** | **Built & verified live** | Live Component Linux VM + Android 13 `com.android.calculator2` (`GLES: Mesa, virgl (RBT Render/1), OpenGL ES 2.0 Mesa 26.0.8`, `pipeline=SkiaGL`, real i915 render timing): evaluated `2+3=5` pixel-verified against `5+0` and distinct from `5+1`, revoked cleanly from Home, and `test_waydroid_accel` passed with **75 spoof/mutation attacks rejected**. |
| **`Video/1` Core, `VaApi.fs`, `Dxva2.fs` & Real Intel ARL Hardware** | **Built & verified (staging)** | `test_video1.fsx` passed; freestanding `rbtc` compiled `video1_rbt_c.o` (`RBT_C`) and `video1_rbt_nt.obj` (`RBT_NT`); real `/dev/dri/renderD128` (`iHD_drv_video.so` VA 1.20) verified H.264/HEVC decode, encode, and zero-copy VA-API transcode. |
| **`hv_video_vsock` + `virtio_gpu_drv_video.so` + `libc2_rbt_hal.so`** | **Built & verified (staging)** | `hv_video_vsock.rbo` compiled cleanly under `rbtc --kernel`; `video1_ihd_server` end-to-end Intel iHD hardware proof completed with `decoded=4 encoded=1 txFrameReadyBytes=192` (`4 x 48B`), **`wirePixelBytes=0`**, and **`0` leaked VA surfaces/contexts/dmabuf FDs**. |
| **Standalone `rbt-media` container & bitstream library** | **Built & verified (`/home/rbt-dev/Dev/rbt-media`)** | **150/150 PASS** (`Rbt.Media.Tests.fsx` including `ffmpeg`/`ffprobe` interop & fuzzing); `dotnet build` 0 warnings (`TreatWarningsAsErrors=true`) and freestanding `rbtc --kernel` clean (0 undefined symbols). |
| **Unified `Video/1` HW-first + per-client `PackageRead` SW fallback broker** | **Built & verified (staging — `video1-sw-broker`)** | **73/73 PASS** (`test_video_sw_broker.fsx`): HW-first routing, `PackageRead` (role 16) SW worker (`libdav1d`/`libopus`) with zero-copy shared `.text` + caller-`Launch.Root` isolation + `AppPrivateCodec` (`ProRes`), freestanding `rbtc --kernel` clean. |
| **Pure-F# In-Guest Dinah + `Video/1` + `Mp4Mux` + `virtio-fs` Recorder** | **Built & verified (staging — `dinah-video1-recorder`)** | **18/18 PASS** (zero QMP/VNC): real Intel ARL HW H.264 encode + `Mp4Mux` landed via pure-F# `vhost-user-fs` into `dinah_hw_demo.mp4` (`ffprobe` + `ffmpeg -v error` 0 decode errors) plus capability-revocation & QEMU `vhost-user-fs-pci` boot probe. |
| **Pure-F# `virtio-fs` guest + `vhost-user-fs` host daemon** | **Built & verified (staging)** | `test_virtiofs.fsx` loopback & security jail tests passed; `driver-virtio-fs.rbo` (74,729 B) compiled standalone; `vhost-user-fs` built cleanly on .NET 10. |
| **End-to-end 60s Waydroid + `Video/1` + `virtio-fs` live demo capture** | **Staged / Ready to run** | Demo runbook (`DEMO-RUNBOOK.md`), 6 verified `x86_64` APKs, 1080p60 H.264/HEVC test clips, and `vhost-user-fs` share scripts are staged; full live multi-app recording run inside QEMU/KVM is ready to execute. |
