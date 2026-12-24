---
title: Capabilities All the Way Down
date: 2026-12-10
slug: capabilities-all-the-way-down
summary: How rbt-os and Dinah eliminate ambient authority across HTTP parsing, routing, and content delivery.
tags: [security, capabilities, architecture]
author: rbt-os team
---

In conventional servers, a bug in a Markdown parser or route handler can open arbitrary files or dial out on the network. In *Dinah* on *rbt-os*, those powers simply do not exist inside the unit.

![rbt-os + Dinah badge](/media/badge.svg)

## Explicit wiring

1. `http.dinah` parses bytes and builds responses with zero imports.
2. `router.dinah` matches literal paths, `:param` segments, and `*rest` wildcards.
3. `markdown.dinah` escapes every untrusted character and filters link schemes.
4. `cms.dinah` reads posts and media strictly through a `store` object.
5. `server.dinah` drives TCP purely through the `tcp` capability and cleans up sockets with `defer`.

- Path traversal attempts like `../etc/passwd` and `%2e%2e/secret` are rejected before touching the store.
- Header values are checked for CR/LF injection before emission.
- Responses preserve `Content-Length` on `HEAD` requests while omitting the body.

Read more in the [RSS feed](/rss.xml) or check [`/healthz`](/healthz).
