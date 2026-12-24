---
title: Running Postgres Without a VM
date: 2026-12-20
slug: postgres-zero-vm
summary: Shared memory regions, block capabilities, and ring-3 PAL services power native workloads alongside Dinah on rbt-os.
tags: [postgres, shm, rbt-os]
author: rbt-os team
---

Native ring-3 services on **rbt-os** talk to the kernel through typed `CapRpc` endpoints backed by shared memory (`Shm/1`) and generic block capabilities (`Block/1`).

![rbt-os + Dinah badge](/media/badge.svg)

### Same discipline, different workload

Whether the process is **PostgreSQL** persisting pages over `Block/1` or **Dinah** serving blog posts over `NetText/1` and `ContentStore/1`, the host grants only the exact interfaces the service needs:

- `NetText/1` for listening, accepting, reading, writing, and closing TCP sockets.
- `ContentStore/1` for read-only listing and fetching of posts and media blobs.
- `Log/1` for structured diagnostics without granting arbitrary I/O.

> Zero ambient authority scales from a 300-line HTTP server to a full database engine.
