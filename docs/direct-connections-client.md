# Direct connections — desktop client

The desktop reaches a Silo server's API host directly over UDP for media, as the official client contract describes (`docs/direct-connections-api.md` and `docs/architecture/direct-connections.md` in `Silo-Server/silo-server`; read at `47b4bfa681f4b698661f5b87c81a7ad4b7a26a00`, December 9, 2026). Control and signaling stay on the saved HTTPS address. Only media goes over the direct path.

This document is the contract between the two halves of the desktop implementation: the engine helper process and the app. Change both halves and this file together.

## Why a helper process

The direct protocol (revision `"1"`) is the `github.com/darthShadow/shunpike` engine: Tailscale discovery over a DERP WebSocket, a NAT-traversed UDP path, then QUIC v1 and HTTP/3 on that same socket with a pinned server key. .NET's QUIC stack cannot share a UDP socket with discovery, and there is no .NET implementation of the discovery protocol. The desktop therefore runs the first-party Go engine, unmodified, in a child process, `SiloPlayer.DirectEngine.exe`.

A separate process is also the security boundary: the code that parses packets from the internet holds no access token, no refresh token and no profile token, and a fault in it cannot take the player down.

## Parts

| Part | Where | Role |
|---|---|---|
| Engine helper | `native/direct-engine/` (Go source), `libs/direct-engine/SiloPlayer.DirectEngine.exe` (pinned build) | Runs the shunpike engine, keeps it registered, and serves a loopback HTTP gateway to the API host |
| Engine host | `src/SiloPlayer.Core` | Starts, supervises and stops the helper; speaks the control protocol |
| Direct connection service | `src/SiloPlayer.Core` | Capability read, node key, enrollment and renewal, withdrawal, state |
| Media routing | `src/SiloPlayer.Core`, `src/SiloPlayer` | Sends `media_transport`, and sends a direct session's media requests through the gateway |

## Engine helper

### Build

- Pure Go, `CGO_ENABLED=0`, `GOOS=windows`, `GOARCH=amd64`, built with the Go version in `native/direct-engine/go.mod` and `GOTOOLCHAIN=local`, `GOWORK=off`, `-trimpath`, `-buildvcs=false`, `-ldflags "-s -w -buildid="`. The same source and toolchain must give the same bytes.
- `go.mod` requires `github.com/darthShadow/shunpike` at the version the server pins, and carries the two `replace` lines its README requires (the quic-go and Tailscale forks). No other fork, no `shunpike_research` tag.
- `libs/direct-engine/engine.json` records the binary's SHA-256, the Go version, the shunpike, quic-go fork and Tailscale fork versions, and the protocol revisions the helper supports. `installer/build.ps1` refuses a binary that does not match it, as it does for libmpv.
- `libs/direct-engine/THIRD-PARTY-NOTICES.txt` carries the license texts of every module linked into the binary.

### Process rules

- The helper takes no command-line arguments that carry secrets and reads no configuration from environment variables or files. The app starts it with an environment that holds only `SystemRoot`, `windir`, `TEMP` and `TMP`, because the Tailscale packages read `TS_*` debug variables.
- It writes no file and no registry value.
- Secrets (the node private key, tickets, the gateway token) arrive only on standard input and are never logged or echoed.
- It exits when standard input closes. The app also places it in a job object that ends it when the app exits.
- Relayed data is never allowed: signaling carries discovery only.

### Control protocol

Standard input and standard output carry one JSON object per line, UTF-8, at most 65,536 bytes per line. Standard error is unused. Unknown members are ignored; an unknown `op` is answered with an `error` event and changes nothing.

App to helper:

| `op` | Members | Meaning |
|---|---|---|
| `start` | `protocol` (1), `coordination_url`, `node_private_key` (64 hex), `host` (`node_key`, `tls_pin`), `stun_servers`, `gateway_token` (64 hex), `policy` (`ack_decimation`, `receive_window_mib`, both optional), `port_mapping` (bool), `ticket` (optional) | First message. Starts the engine and the gateway and answers `started` with the public node key. Sent once. The coordination client starts when the first ticket arrives, here or in a `ticket` message, because the app needs the public key to enroll before it has a ticket |
| `ticket` | `ticket` | Sets or replaces the ticket sent on every coordination request. The first one starts the coordination client |
| `update` | `host`, `policy`, `stun_servers` (each optional) | New values after a capability refetch. A changed `host` closes connections to the old key. `policy` applies to new connections |
| `stop` | none | Close everything and exit with code 0 |

`coordination_url` is absolute `https` with no user information, query or fragment. The helper appends `/registration`, `/netmap` and `/signal` to it and sends `Silo-Signaling-Ticket` and nothing else on those requests. Its TLS uses the platform's system trust. `tls_pin` never authenticates `coordination_url`.

Helper to app:

| `ev` | Members | Meaning |
|---|---|---|
| `started` | `protocol`, `node_key`, `gateway_port`, `udp_port`, `engine_version`, `protocol_revisions` | The gateway is listening and the engine runs. The first registration may still be in progress |
| `path` | `state` (`none`, `direct`, `direct_mapped`), `since` | The class of the path to the API host. Sent on every change |
| `coordination` | `state` (`ok`, `retrying`, `rejected`), `status`, `retry_after_ms` | `rejected` is a `401` or `403`: the app enrolls again and sends `ticket`. Until then the engine has no peers |
| `log` | `level`, `msg` | Diagnostics, with no secret, ticket, key or full URL query in it |
| `error` | `code`, `msg` | A refused control message or a failed start (`bad_request`, `already_started`, `bind_failed`, `engine_failed`) |
| `stopped` | `reason` (`stop`, `input_closed`, `fatal`) | Last line before exit |

### Gateway

The gateway is how media leaves the app. It forwards a request to the API host's node key over the direct path and to nothing else.

- It listens on `127.0.0.1` only, on a port the system picks, and speaks HTTP/1.1 without TLS.
- Every request carries `Silo-Gateway-Token`. A missing or wrong token gets `403` and the connection is closed. The comparison is constant-time.
- `Host` must be `127.0.0.1:<port>`. A request with an `Origin` or `Referer` header is refused with `403`. This keeps a web page on the same machine from using the gateway.
- Only `GET` and `HEAD`, in origin form (`/path?query`), with no dot segments. Anything else gets `405` or `400`.
- The request path is the logical URL's path with the saved base URL's path prefix removed. The logical `https://example.com/silo/api/v2/stream/abc` is sent as `/api/v2/stream/abc`.
- Request headers are forwarded end to end except `Host`, `Silo-Gateway-Token`, `Cookie`, `Proxy-*` and the hop-by-hop set. The helper adds no credential.
- The response status, end-to-end headers and body are streamed back as they arrive. A `421` from the server is passed on as `421`. When the reader goes away the upstream stream is canceled.
- When no response can be had from the server the gateway answers `502` with `Silo-Gateway-Error`: `path_not_ready`, `upstream_timeout`, `upstream_failed` or `stopping`. The app treats `502 path_not_ready` like `421`.
- Limits: 32 KiB of request headers, 10 seconds to send them, 64 requests at once.

## App rules

These restate the official client contract for this app.

1. Direct is used only when the capability document has `state` `available`, `allowed` true, the `api` host `available`, a `protocol_revision` the installed helper lists, and the saved server address is `https` with a certificate that Windows trusts. A plain-HTTP address or one the app accepted by its own verification never enrolls.
2. One node key per server and account, kept in Windows Credential Manager under that server. It is never reused for another server or account. `409 direct_node_key_conflict` makes a new key.
3. The app enrolls with its login session, `X-Silo-Device-Id` and the setting `playback.connection_path` (`automatic` or `direct_only`), renews at half the remaining lease, and withdraws on sign-out. Changing the setting enrolls again.
4. `media_transport` is `direct` on start, replan and the probe only while the device is enrolled and the helper has reported `started`. Otherwise it is `regular`. Downloads never ask for `direct`.
5. When a plan says `direct`, every media request for the saved base URL goes through the gateway, and only those. Requests to any other origin, and all API calls, are unchanged.
6. `421`, or `502 path_not_ready`, on a direct media request: with `automatic` the app replans with `media_transport=regular`; with `direct_only` it stops and offers a switch to Automatic. Neither lowers the learned bandwidth limit.
7. The bandwidth test of an enrolled device sends the probe with `regular`, then `direct`, and returns each `Silo-Connection-Receipt` as `connection_receipt`.
8. Path labels: Direct, Direct (mapped port) and Regular. The desktop has no local route yet, so Local is not shown.

## What is not built

- A local (LAN) route.
- Path MTU discovery on Windows: the upstream engine sets Don't Fragment on Linux and macOS only, so packets stay at the QUIC minimum size.
