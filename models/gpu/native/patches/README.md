# libvfio-user patches for QEMU 10.2 `vfio-user-pci`

`0001-fakegpu-qemu-compat.patch` applies on libvfio-user
`4db31778cd2a065c0d5e6326b1d7dcb7302738d5` (`native/build.sh` pins it). It fixes
three incompatibilities between QEMU 10.2's vfio-user client and libvfio-user. All
three affect server-to-client DMA over the socket (`VFIO_USER_DMA_READ` /
`VFIO_USER_DMA_WRITE`). That path is used for guest memory that QEMU did not share
with an fd: everything without `share=on`, and the low-RAM/ROM ranges even with it.
The patch also adds a non-upstream hook, `vfu_fakegpu_set_msg_hook`, that the
frontend uses for Python-compatible protocol traces. It is not discussed here.

References. Line numbers are for these exact versions:

* **QEMU v10.2.0**: `hw/vfio-user/protocol.h`, `hw/vfio-user/pci.c`,
  `hw/vfio-user/proxy.c`. The protocol spec is `docs/interop/vfio-user.rst`.
  In 10.2 the spec lives under `docs/interop/`; `docs/devel/vfio-user.rst`
  does not exist there.
* **libvfio-user 4db31778** (unpatched): `include/vfio-user.h`,
  `lib/libvfio-user.c`, `lib/tran_sock.c`.

QEMU is `/usr/bin/qemu-system-x86_64` 10.2.1 here. The citations were checked
against the v10.2.0 sources, and the behaviour was reproduced with 10.2.1.

**Supported mode.** Guest RAM shared with an fd
(`-object memory-backend-memfd,...,share=on -machine memory-backend=...`).
libvfio-user then mmaps it, and the frontend copies directly:
`VFU_SGL_DIRECT_ACCESS`, plus the frontend's own fast path on the mapped address.
None of the issues below are hit for that memory. Message DMA is a fallback. The
frontend logs a `WARNING: DMA ... is going through vfio-user messages` line with
the IOVA and length the first time it is used. In the canonical i915 run with
`SHARED_MEMORY=1`, it is never used.

## Upstream status

| Issue | Status |
|---|---|
| 1. 32-bit `count` in DMA_READ/WRITE | QEMU bug, **fixed upstream in QEMU v11.1.0**: e64eb57443 "correct protocol for DMA reads/writes" and aad4254c6d "fix DMA write reply". Affects QEMU < 11.1. |
| 2. Partial non-blocking send treated as complete (`hw/vfio-user/proxy.c` `vfio_user_send_qio` / `vfio_user_send_queued`) | QEMU bug, **not reported upstream** (reporting is the maintainer's call). Only QEMU's sends are affected; its receive path handles partial reads (`proxy->part_recv`, `vfio_user_complete`). |
| 3. No twin-socket support in QEMU's client | libvfio-user issue **#279 is open**. QEMU 10.2 does not offer `twin_socket`. |

Nothing has been filed upstream.

## Settings

* `--vfu-dma-layout spec|qemu10|auto`, a frontend flag; the default is `auto`. It
  calls `vfu_fakegpu_set_dma_layout()`. `auto` runs `qemu-system-x86_64 --version`
  (or `$FAKEGPU_QEMU`) and picks `qemu10` for versions before 11.1, otherwise
  `spec`. If the version can't be determined it uses `spec` and logs a warning.
  Without the frontend, the library reads the env var
  `LIBVFIO_USER_DMA_LAYOUT=spec|qemu10` (default `spec`).
* The 32 KiB chunk cap applies to DMA **reads** only (issue 2).
* Message DMA waits time out after 10 s with `ETIMEDOUT`. Nested message DMA is
  refused with `EDEADLK` and a `FAKEGPU: nested message DMA ... refused` log line
  (issue 3).

---

## 1. DMA_READ/DMA_WRITE payload layout: QEMU uses a 32-bit `count`

**Spec** (`docs/interop/vfio-user.rst`):

* `VFIO_USER_DMA_READ` request: `address` at 0 (8 bytes), `count` at 8 (8 bytes)
  (lines 1400–1409).
* `VFIO_USER_DMA_READ` reply: `address` at 0 (8), `count` at 8 (8), `data` at 16
  (lines 1415–1426).
* `VFIO_USER_DMA_WRITE` request: `address` at 0 (8), `count` at 8 (8), `data` at
  16 (lines 1440–1451).
* `VFIO_USER_DMA_WRITE` reply: `address` at 0 (8) and `count` at 8 with size
  **4** (lines 1458–1467). This disagrees with the other three tables and looks
  like a typo in the spec itself.

**QEMU 10.2** (`hw/vfio-user/protocol.h:209-214`):

```c
typedef struct {
    VFIOUserHdr hdr;      /* 16 bytes */
    uint64_t offset;
    uint32_t count;       /* 4 bytes, not 8 */
    char data[];          /* payload offset 12, not 16 */
} VFIOUserDMARW;          /* sizeof == 32: 4 bytes of tail padding */
```

* `vfio_user_dma_read()` (`hw/vfio-user/pci.c:87`) builds its reply with
  `size = msg->count + sizeof(VFIOUserDMARW)` (`pci.c:105`) and sends it with
  `vfio_user_send_reply(proxy, &res->hdr, size)` (`pci.c:118`). The reply payload
  is therefore `offset(8) count(4) data(count) pad(4)`, with the data at payload
  offset 12.
* `vfio_user_dma_write()` (`pci.c:135`) reads the data from `msg->data`, at payload
  offset 12. It requires `hdr.size >= sizeof(*msg)` (`pci.c:141`) and
  `count <= hdr.size - sizeof(*msg)` (`pci.c:146`). Together these mean the
  request must be `16 + 12 + count + 4` bytes long. It replies with the header
  only: `vfio_user_send_reply(proxy, &msg->hdr, sizeof(msg->hdr))` (`pci.c:156`).
  The spec says the reply carries `address` and `count`.

**libvfio-user** follows the spec. `struct vfio_user_dma_region_access { uint64_t
addr; uint64_t count; uint8_t data[]; }` is at `include/vfio-user.h:157-161`.
`vfu_dma_transfer()` (`lib/libvfio-user.c:2416`) works as follows:

* It sizes the buffer as `sizeof(struct vfio_user_dma_region_access) + count`
  (`:2478`).
* For a write, it puts the data at `rbuf + sizeof(*dma_req)`, which is offset 16
  (`:2505`).
* It requires `dma_reply->addr == dma_req->addr && dma_reply->count ==
  dma_req->count` as 64-bit values (`:2529-2539`).
* For a read, it copies the data from `rbuf + sizeof(*dma_reply)`, offset 16
  (`:2543`).

**Effect with QEMU 10.2.**

* Every read reply was rejected. Its 64-bit `count` is QEMU's 32-bit count with
  the first 4 data bytes in the upper half. We logged `bad reply to DMA transfer:
  request:0xf0000,64 reply:0xf0000,8784271137610661952`.
* Every write would have put 4 zero bytes (the high half of the 64-bit count) at
  the target address and shifted the data by 4 bytes.

**Fixed upstream** in QEMU v11.1.0 (e64eb57443, aad4254c6d). From 11.1 on, QEMU
uses the spec layout.

**Patch.** The layout is an explicit setting (see *Settings*), `qemu10` or `spec`.
It is not auto-detected from the reply: in both layouts a read reply is
`count + 16` payload bytes, so they can't be told apart reliably. (An earlier
version guessed from the `count` field and would have accepted a 10.2 reply as
spec layout whenever the first 4 data bytes were zero, shifting the data.)

* `qemu10`:
  * Read requests are `{u64 addr; u64 count}`; QEMU reads the low 32 bits.
  * Read replies are parsed as `addr(8) count(4) data pad(4)`.
  * Write requests are `addr(8) count(4) data(count) pad(4)`, the size QEMU's
    check needs. A header-only write reply is accepted.
* `spec`:
  * Requests and replies are `addr(8) count(8) data`.
  * A write reply with `addr` and `count` is checked; a header-only reply is
    accepted.
* Either way, a reply whose `addr` or `count` doesn't match fails loudly with
  `bad reply to DMA transfer (<layout> layout)`. This was checked by forcing
  `spec` against QEMU 10.2: every read failed with that error; none was silently
  shifted. That check can't catch a reply that happens to match by chance, so
  the setting has to be right.

## 2. QEMU truncates large messages: a partial non-blocking write is treated as complete

Only QEMU's **send** side is affected. Its receive side keeps a partially
received message in `proxy->part_recv` / `proxy->recv_left` and completes it in
`vfio_user_complete()` (`proxy.c:185-219`; partial state saved at `:381`). So large server→client
`VFIO_USER_DMA_WRITE` requests are fine. The broken case is QEMU's reply to a
large `VFIO_USER_DMA_READ`.

**Spec.** The header `Message size` field "contains the size of the entire
message, including the header" (`docs/interop/vfio-user.rst:406,431`). A receiver
reads exactly that many bytes. `max_data_xfer_size` defaults to 1048576
(`:520-522`), and the server may request up to that much per DMA message
(`:348-350`). The spec says nothing about transport-level partial writes; this
issue is a QEMU implementation bug.

**QEMU 10.2** (`hw/vfio-user/proxy.c`):

* `vfio_user_send_qio()` (`:62`) makes a single
  `qio_channel_writev_full(proxy->ioc, &iov, 1, ...)` call for the whole message
  (`:79`). It returns the number of bytes written, which on the non-blocking
  socket may be less than `hdr->size`.
* Its callers check only for `QIO_CHANNEL_ERR_BLOCK` (no bytes written) and `-1`:
  * `vfio_user_send_queued()` (`:606`, inline send at `:632`)
  * `vfio_user_send_one()` (`:459`, `:465`)
* For any other return value they treat the message as fully sent ("Sent - free
  async, add others to pending", `:648`). The unwritten tail is never sent.

**Effect.** A `VFIO_USER_DMA_READ` of about 1 MiB gets a reply bigger than the
AF_UNIX socket buffer (around 200 KiB by default). QEMU writes part of it and drops
the rest. libvfio-user receives the reply in `tran_sock_recv_fds()`
(`lib/tran_sock.c:199`) with `recv(..., MSG_WAITALL)` (`:239-240`) and blocks
forever. QEMU's own vCPU requests then time out in `vfio_user_send_wait()`
(`proxy.c:725`, "timed out waiting for reply"), and the guest reads `0xffffffff`.
Reproduced: 4 KiB and 64 KiB reads work, `0xfffc0` bytes hangs.

**Status.** Not reported upstream.

**Patch.** Cap each DMA **read** at `FAKEGPU_DMA_READ_CHUNK = 32 KiB`, well below
the default socket buffer. Writes are not capped: libvfio-user's own socket is
blocking and sends whole messages, and QEMU reassembles partial reads. The proper
fix belongs in QEMU: keep the unwritten remainder on the `outgoing` queue.

## 3. No twin-socket support in QEMU: server DMA requests and client requests share one socket

**Spec** (`docs/interop/vfio-user.rst`):

* Server-to-client commands and their replies "can optionally be passed across a
  separate socket" (`:205-210`).
* "it is still illegal for implementations to stall command or reply processing
  indefinitely while waiting for replies on the other channel, as this may lead
  to deadlocks" (`:216-218`).
* Twin-socket mode is negotiated only "if and only if the client has indicated
  support … by setting `twin_socket.supported`" (`:561-572`). It is optional but
  "strongly recommended" for servers that send server-to-client commands
  (`:589-591`).

**QEMU 10.2** does not advertise `twin_socket`. `caps_json()`
(`hw/vfio-user/proxy.c:1263-1284`) only puts migration, max_msg_fds,
max_data_xfer_size, pgsizes, max_dma_maps and write_multiple. As a result:

* Incoming server requests are queued to a bottom half:
  `QTAILQ_INSERT_TAIL(&proxy->incoming, ...); qemu_bh_schedule(proxy->req_bh)`
  (`proxy.c:177-178`).
* That bottom half runs in the main loop with the BQL held, as noted in the
  comment "Runs off main loop, so BQL held" (`hw/vfio-user/pci.c:179`,
  `vfio_user_pci_process_req` at `:181`).
* A vCPU doing a non-posted region access waits in `vfio_user_send_wait()`
  (`proxy.c:703`, `qemu_cond_timedwait` at `:725`) while still holding the BQL.

So QEMU can send a request on the same socket while the server is waiting for its
DMA reply, and it can't answer the server's DMA request until the server has
replied.

**libvfio-user** supports twin sockets only when the client offers them
(`lib/tran.c:139-152`). Otherwise `vfu_dma_transfer()` uses `tran->send_msg`
(`lib/libvfio-user.c:2507`, `:2512`), which waits for the reply in
`tran_sock_recv_fds()`. A message that is not the expected reply fails there with
`EINVAL` (`lib/tran_sock.c:210-235`). The library itself warns about this
configuration: "You are using libvfio-user in a configuration that issues
client-to-server commands, but without the twin_socket feature enabled … See
https://github.com/nutanix/libvfio-user/issues/279" (`lib/tran_sock.c:616-619`).

**Status.** libvfio-user issue #279 is open. QEMU 10.2 doesn't implement twin
sockets.

**Patch.** `dma_msg_interleaved()` sends the DMA request with
`tran_sock_send()`, then reads messages until its reply arrives. Any client
request that arrives in between is validated, received and dispatched in place:
`is_valid_header` → `recv_body` → `should_exec_command` → `handle_request`, the
same path `vfu_run_ctx()` takes. This is what the original Python backend
(`scripts/fake_gpu_vfio_user.py`, `_client_request`) did. Device callbacks can
therefore run inside a DMA call.

Two safeguards:

* **No nesting.** If a request handled while waiting triggers another message
  DMA, the inner wait could consume the outer reply, and the outer loop would
  then wait forever. So a second message DMA while one is in flight is refused
  with `EDEADLK` and a `LOG_ERR` line, instead of queueing replies by `msg_id`.
  DMA that goes through an mmapped region is unaffected.
* **Timeout.** A wait with no message from the client for 10 s fails with
  `ETIMEDOUT`. A late reply after that would reach `vfu_run_ctx` as a stray
  message. This is only a backstop against hangs.

The clean fix is twin-socket support in QEMU's client.
