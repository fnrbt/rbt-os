---
title: Hello from rbt-os and Dinah
date: 2026-12-01
slug: hello-rbt-os
summary: Serving a static, read-only blog directly from a capability-safe Dinah HTTP/1.1 server running on rbt-os.
tags: [rbt-os, dinah, http]
author: rbt-os team
---

Welcome to the first post served by **rbt-os** and **Dinah**.

This entire site runs without a reverse proxy, without ambient filesystem access, and without a web-editable admin panel. Sit it behind Cloudflare for TLS and edge caching, and the origin stays tiny and deterministic.

![Powered by rbt-os and Dinah](/media/badge.svg)

## Why read-only?

- Smaller attack surface: no uploads, no sessions, no SQL injection.
- Explicit authority: the CMS only receives a read-only `store` capability.
- Predictable responses: immutable assets ship with `ETag`, `304 Not Modified`, and single byte `Range` (`206 Partial Content`).

```dinah
var cms = cmsUnit.createCms(config, readOnlyStore, {http, router, markdown})
serverUnit.serve(tcpCap, cms.handle, log, {http, port: 8080})
```

> Everything is a capability. If a handler cannot name it, it cannot touch it.
