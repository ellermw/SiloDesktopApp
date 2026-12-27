# Direct connections — desktop client

The desktop reaches a Silo server's API host directly over UDP for media, as the official client contract describes (`docs/direct-connections-api.md` and `docs/architecture/direct-connections.md` in `Silo-Server/silo-server`; read at `cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565`, December 25, 2026). Control and signaling stay on the saved HTTPS address. Only media goes over the direct path.

This document is the contract between the two halves of the desktop implementation: the engine helper process and the app. Change both halves and this file together.

## Why a helper process

The direct protocol (revision `"1"`) is the `github.com/darthShadow/shunpike` engine: Tailscale discovery over a DERP WebSocket, a NAT-traversed UDP path, then QUIC v1 and HTTP/3 on that same socket with a pinned server key. .NET's QUIC stack cannot share a UDP socket with discovery, and there is no .NET implementation of the discovery protocol. The desktop therefore runs the first-party Go engine, unmodified, in a child process, `SiloPlayer.DirectEngine.exe`.

The helper is a fault boundary, not a privilege boundary. A fault in the code that parses packets from the internet cannot take the player down, and the helper is never given the refresh token, the profile token or the coordination credentials of anything but its own ticket. It does run as the same Windows user, and media requests that pass through its gateway carry the account's access token to the server, as they do on the regular path. So the helper never logs a request line, header or query, and keeps nothing from a request after that request ends.

## Parts

| Part | Where | Role |
|---|---|---|
| Engine helper | `native/direct-engine/` (Go source), `libs/direct-engine/SiloPlayer.DirectEngine.exe` (pinned build) | Runs the shunpike engine, keeps it registered, and serves a local gateway to the API host |
| Engine host | `src/SiloPlayer.Core` | Starts, supervises and stops the helper; speaks the control protocol |
| Direct connection service | `src/SiloPlayer.Core` | Capability read, node key, enrollment and renewal, withdrawal, state |
| Media routing | `src/SiloPlayer.Core`, `src/SiloPlayer` | Sends `media_transport`, and sends a direct session's media requests through the gateway |

## Engine helper

### Build

- Pure Go, `CGO_ENABLED=0`, `GOOS=windows`, `GOARCH=amd64`, built with the Go version in `native/direct-engine/go.mod` and `GOTOOLCHAIN=local`, `GOWORK=off`, `-trimpath`, `-buildvcs=false`, `-ldflags "-s -w -buildid="`. The same source and toolchain must give the same bytes.
- `go.mod` requires `github.com/darthShadow/shunpike` at the version the server pins, and carries the two `replace` lines its README requires (the quic-go and Tailscale forks). No other fork, no `shunpike_research` tag.
- `libs/direct-engine/engine.json` records the SHA-256 and length of the binary as built (before any code signing), the Go version, the shunpike, quic-go fork and Tailscale fork versions, and the protocol revisions the helper supports. `installer/build.ps1` refuses a binary that does not match it, as it does for libmpv (see Packaging).
- `libs/direct-engine/THIRD-PARTY-NOTICES.txt` carries the license texts of every module linked into the binary.
- The build fails when the binary links a package on the denylist in `native/direct-engine/build.ps1`: packages that write the registry, install services, change routes, DNS or firewall rules, or open log or state files. magicsock links several Tailscale packages that can do those things (`net/dns`, `wgengine/router`, `net/tstun`, `util/winutil`, `atomicfile`, `tka`) for other parts of them, so the list also names functions, and the check reads the symbol table of an audit build with the same flags: no denied package may have any symbol in the binary, and no denied function may be in it. A package that is only imported, with all of its code dropped by the linker, is reported and allowed.

### Packaging

- The app project copies `libs/direct-engine/SiloPlayer.DirectEngine.exe`, `engine.json` and `THIRD-PARTY-NOTICES.txt` into a `DirectEngine` folder beside the app, in the build and the publish output. Installed, the helper is `<install folder>\versions\<four-part version>\DirectEngine\SiloPlayer.DirectEngine.exe`. The installer copies the whole publish layout and the update pack lists every file of the version, so both carry the folder without a change of their own.
- `installer/build.ps1` checks the helper (`Assert-DirectEngineAsset`) right after the libmpv check. It stops the build when the source binary is missing, is under 1 MB (a Git LFS pointer), does not start with `MZ`, or has a SHA-256 or length other than `engine.json` records, and when any of the three published files is missing or differs from its source. The build receipt records the checked hash as `directEngineSha256`, next to libmpv's `engineSha256`.
- That check runs before the signing stage, because signing changes the bytes and `engine.json` records the unsigned binary. The signing stage signs every EXE and DLL under the publish root, the helper included; there is no separate step for it.
- Firewall: the inbound rule for each authorized version is named `Silo Desktop Direct Connections`, `dir=in action=allow protocol=UDP program=<the version's helper> enable=yes profile=any`, with no remote address limit and no edge traversal. The server can be anywhere, so the rule cannot be limited to the local subnet as the SiloCast rule is; it is limited to UDP and to this one program, which drops everything the server's keys do not authenticate. Without it Windows can show its "allow access" prompt the first time the helper binds its socket. The installer replaces this version's rule (delete, then add) and uninstall deletes every rule of that name. The helper-aware elevated updater authorizes the current and staged versions, using only helper paths derived from the registered installation and found in each version's verified inventory. A failed add is written to the updater's error output and does not fail the update, because the helper still reaches most servers without the rule (replies to its own outbound UDP pass the firewall). Retirement attempts helper rule removal before the required SiloCast deletion, so an already-missing SiloCast rule does not block it. The SiloCast rule itself is unchanged.
- Rollout: this packaging release ships the helper without enabling it. In-app upgrades run the source version's updater, so an older updater cannot add the rule on the first hop. The first elevated update run from the newly installed version attempts to repair its own rule even if it cannot stage the next version. Before shipping a release that starts the helper, ship this helper-aware updater first. For users who can skip that release and go straight from an older updater to a release that starts the helper, use the full installer for that upgrade or keep the helper off until its rule is provisioned.
- A running `SiloPlayer.DirectEngine.exe` inside a version directory keeps that version in use, as a running client or update host does: the process list `SideBySideInstallation.VersionProcessNames` is used by `CheckVersionDirectoryUsage` (installer cleanup, crash recovery and the uninstall check) and by the elevated updater's `IsVersionInUse`. So cleanup never removes a version under a live helper, and uninstall asks to close Silo first.

### Process rules

- The helper takes no command-line arguments and reads no configuration from environment variables or files. The app starts it with an environment that holds only `SystemRoot`, `windir`, `TEMP` and `TMP`, because the Go runtime and the Tailscale packages read `GODEBUG`, proxy and `TS_*` variables.
- It writes no file and no registry value.
- Secrets (the node private key, tickets, the gateway token) arrive only on standard input and are never logged or echoed.
- It exits when standard input closes. The app also places it in a job object that ends it when the app exits.
- Relayed data is never allowed: signaling carries discovery only.
- At start it removes every environment variable except those four, so a variable the linked packages read later cannot change it (for example `SSLKEYLOGFILE`, which would make Tailscale's TLS dialer append TLS keys to a file). Variables read before `main` runs are the app's to keep out. Lines the linked packages write with Go's standard `log` package become `log` events, redacted and rate-limited, instead of standard error.
- It caps its own memory (a Go memory limit set at start), because a paused stream can hold up to its receive window. The limit is 512 MiB: two connection receive windows of 192 MiB (1.5 times the largest stream window, 128 MiB), since an `update` can leave an old connection closing beside a new one, and 128 MiB for the rest.
- Writing an event never blocks the engine: events go through a bounded queue, and `log` events are dropped when it is full.

### Control protocol

Standard input and standard output carry one JSON object per line, UTF-8, at most 65,536 bytes per line. Standard error carries nothing by contract; the app drains it into a bounded log so a Go panic can be read. Both halves ship together, so the helper refuses a message with an unknown member or an unknown `op` (an `error` event, nothing changes), and the app ignores unknown events and members.

App to helper:

| `op` | Members | Meaning |
|---|---|---|
| `start` | `protocol` (1), `coordination_url`, `authority`, `node_private_key` (64 hex), `host` (`node_key`, `tls_pin`), `stun_servers`, `gateway_pipe`, `gateway_token` (64 hex), `policy` (`ack_decimation`, `receive_window_mib`, both optional), `port_mapping` (bool), `ticket` (optional) | First message. Starts the engine and the gateway and answers `started` with the public node key. Sent once. The coordination loop starts when the first ticket arrives, here or in a `ticket` message, because the app needs the public key to enroll before it has a ticket |
| `ticket` | `ticket` | Sets or replaces the ticket sent on every coordination request. The first one starts the coordination loop. A new one makes a waiting loop ask again at once |
| `update` | `host`, `policy`, `stun_servers` (each optional) | New values after a capability refetch. A changed `host` or `policy` replaces the HTTP/3 transport and closes the old one's connections at once |
| `ping` | `id` | Answered with `pong` and the same `id` |
| `stop` | none | Close everything and exit with code 0 |

`coordination_url` is absolute `https` with no user information, query or fragment. The helper appends `/registration`, `/netmap` and `/signal` to it and sends `Silo-Signaling-Ticket` as the only credential on those requests. Its TLS uses the platform's system trust, with no proxy and no redirects. `tls_pin` never authenticates `coordination_url`. `authority` is the saved base URL's host and port; the gateway sends it as `:authority` on the direct path. `gateway_pipe` is 1 to 128 letters, digits, `.`, `-` or `_`. A `ping` `id` is a string of at most 128 bytes or an integer. A member that appears twice, or a member name spelled in another case, is refused like an unknown member. `engine_version` is the shunpike module version linked into the helper, such as `v0.2.0`.

Helper to app:

| `ev` | Members | Meaning |
|---|---|---|
| `started` | `protocol`, `node_key`, `udp_port`, `engine_version`, `protocol_revisions` | The gateway is listening and the engine runs. No coordination request has been sent yet unless `start` carried a ticket |
| `path` | `state` (`none`, `direct`), `port_mapped` (bool) | The path to the API host. Sent on every change of either member. `port_mapped` is true while the engine holds a router port mapping. The helper watches the engine for this; the engine has no notification of its own |
| `coordination` | `state` (`ok`, `retrying`, `rejected`, `host_mismatch`), `status`, `retry_after_ms` | `rejected` is a `401` or `403`: the app enrolls again and sends `ticket`. `host_mismatch`: the netmap's host key is not the `host` the app gave, so the app refetches the capability document |
| `pong` | `id` | Answer to `ping` |
| `log` | `level`, `msg` | Diagnostics, with no secret, ticket, key, header, request path or query in it |
| `error` | `code`, `msg` | A refused control message or a failed start (`bad_request`, `already_started`, `bind_failed`, `engine_failed`) |
| `stopped` | `reason` (`stop`, `input_closed`, `fatal`) | Last line before exit |

### Coordination

The helper runs its own coordination loop over the engine (`Registration`, `RegistrationChanged`, `SetRegions`, `SetPeers`), not the module's `coordclient.Run`, because that client applies every host and region a netmap names, hides the status and `Retry-After` of a failed request, gives up when its first request fails, expires the peers on `401` and `403`, and cannot be woken by a new ticket. Like the module's client it names one signaling region, ID 0 at `coordination_url` + `/signal`.

- It registers when the engine's registration changes and every `refresh_seconds`, and long-polls the netmap, as the module's client does, with the same timeouts (15 seconds for a registration, `protocol.NetmapRequestTimeout` for a netmap) and backoff (one second doubling to thirty over failures in a row, never less than `Retry-After`, capped at one minute; a round that reached `ok` starts the count again). A failed request ends the round: after the wait the loop registers again and asks for the netmap without a version. Unlike the module's client, it does not keep the netmap version after a `429`.
- `status` is the HTTP status of the failed request, absent when no answer came. `retry_after_ms` is the wait before the next attempt, absent for `ok` and `rejected`. A new ticket, a new `host` or a new engine cuts a wait short.
- It refuses a netmap that carries `regions` and applies nothing from it, and keeps only the host whose `node_key` equals the `host` the app gave. Any other host is dropped. The server lists only its API host and never sends regions, so anything else is not this server's netmap. A netmap with regions, or with hosts but not this one (which clears the peers), is reported as `host_mismatch` and asked for again on the backoff. A netmap with no hosts clears the peers and is `ok`.
- On `401` or `403` it reports `rejected` and stops asking until a new ticket arrives. It does not tear down the peer: the peer's lease ends on its own schedule, and the server refuses media from a withdrawn device with `421`.
- Signaling uses the engine's WebSocket dialer with the ticket and an empty `User-Agent`. That dialer's transport offers `Accept-Encoding: gzip` on the handshake, whose answer has no body.
- When every STUN probe fails (UDP blocked, or no STUN server answers), the engine's netcheck measures the signaling region over HTTPS: `GET /derp/latency-check` on the coordination URL's host and port, with no credential, verified against the system roots. This is the engine's behaviour, not the helper's, and the only request outside the three coordination paths.

### Gateway

The gateway is how media leaves the app. It forwards a request to the API host's node key over the direct path and to nothing else.

- It listens on the named pipe `\\.\pipe\<gateway_pipe>`, where `gateway_pipe` is a random name the app chose for this start. The pipe's access list allows only the current user, it refuses remote clients, and it is created as the first instance of that name so nothing can have taken the name before. It speaks HTTP/1.1 with keep-alive. A browser page, another Windows user and another machine cannot open it at all. The app checks that the process serving the pipe is the helper it started.
- Every request carries `Silo-Gateway-Token`. A missing or wrong token gets `403` and the connection is closed. The comparison is constant-time. The token is a second lock, in case another process of the same user finds the pipe.
- Only `GET` and `HEAD`, in origin form (`/path?query`), with no dot segments. Anything else gets `405` or `400`.
- The request path is the logical URL's path with the saved base URL's path prefix removed. The logical `https://example.com/silo/api/v2/stream/abc` is sent as `/api/v2/stream/abc`.
- Request headers are forwarded by allowlist: `Range`, `If-Range`, `If-Match`, `If-None-Match`, `If-Modified-Since`, `If-Unmodified-Since`, `Accept`, `Accept-Language`, `Authorization`, `User-Agent`, `X-Profile-Id`, `X-Profile-Token` (the profile identity some media routes are authorized by), and names that begin with `X-Silo-` or `Silo-` other than `Silo-Gateway-Token`. Everything else is dropped, `Cache-Control` and `Cookie` included. The gateway sets `Accept-Encoding: identity`, so nothing is compressed or decompressed on the way. The helper adds no credential.
- Before it dials, the gateway checks that the API host is a current peer with a direct path. When it is not, it waits at most three seconds for one and then answers `502 path_not_ready`. It never waits out a handshake timeout.
- The response status, end-to-end headers and body are streamed back as they arrive. A `421` from the server is passed on as `421`. When the reader goes away the upstream stream is canceled. The gateway follows no redirect.
- `Silo-Gateway-Error` is the gateway's own header: one in the server's response is dropped, so a server `502` never reads as a gateway failure.
- When no response can be had from the server the gateway answers `502` with `Silo-Gateway-Error`: `path_not_ready` (no peer, no direct path, or the dial failed), `pin_mismatch` (the server's key is not `tls_pin`), `upstream_timeout`, `upstream_failed` or `stopping`. In detail: `path_not_ready` also covers a failed or timed-out QUIC handshake, a QUIC connection that closed or went idle (the engine closes it when the lease ends), and a transport that `update` replaced; `upstream_timeout` is no response headers within 60 seconds while the direct path is up (`path_not_ready` when it went away meanwhile); `upstream_failed` is a request stream that failed on a live connection.
- The HTTP/3 client is the helper's own, built from the module's parts (`peerhttp3.PinnedTLS`, `Policy.QUICConfig`, a QUIC transport on `Engine.PacketConn`, `Engine.TrackConnection`), not `peerhttp3.Transport`: after a failed dial that transport waits up to the 20-second handshake timeout for a new identity, and it cannot tell a pin mismatch from another failure. One client serves one `host` and `policy`; a dial is bounded by five seconds.
- The request's `Host` header is not checked: the pipe's access list and the token are the locks.
- Limits: 32 KiB of request headers, 10 seconds to send them, 64 requests at once (another gets `503` with `Silo-Gateway-Error: busy` and `Retry-After: 1`), 128 connections.

## App rules

These restate the official client contract for this app.

1. Direct is used only when the capability document has `state` `available`, `allowed` true, the `api` host `available`, a `protocol_revision` the installed helper lists, and the saved server address is `https` with a certificate that Windows trusts. A plain-HTTP address never enrolls. The app refetches the document after sign-in, a profile change, a server change, coming to the foreground, waking from sleep, a network change, a capability invalidation event, and when the helper reports `host_mismatch` or the gateway `pin_mismatch`. A document that turns `disabled`, `not_configured` or lists the host `unavailable` stops the helper; `draining` keeps a running session and starts no new one.
2. One node key per server identity and account, kept in Windows Credential Manager. The server identity is `server_id` from `/api/v2/system/identity`, not the saved address, so two saved addresses of one server share a key. It is never reused for another server or account. `409 direct_node_key_conflict` makes a new key. Only one app instance per server identity and account enrolls (a named mutex); another instance stays on the regular path.
3. The app enrolls with its login session, `X-Silo-Device-Id` and the setting `playback.connection_path` (`automatic` or `direct_only`), renews at half the remaining lease, and withdraws and deletes the key on sign-out. Changing the setting enrolls again. `409 direct_device_limit` is shown as the limit. `coordination_url` beginning with `/` is appended to the saved base URL, keeping its path; an absolute `https` URL is used as is.
4. `media_transport` is `direct` on start, replan and the probe only while the device is enrolled and the helper has reported `started`. Otherwise it is `regular`. A failure recovery and a seek of a regular session keep it regular (see "Playback side"). Downloads never ask for `direct`. The field is sent only to a server whose capability document shows direct connections.
5. When a plan says `direct`, every media request for the saved base URL goes through the gateway, and only those: progressive streams, manifests, segments, subtitles and fonts. One HTTP handler does this for every fetcher. It keeps the logical URL everywhere, matches the saved base URL by scheme, host, port and path prefix, maps to the gateway only as it sends, follows no redirect, and puts the logical URL back on the response. libmpv is never given a gateway address: what it would fetch itself goes through the app. The session keeps its transport across a seek or re-anchor. Requests to any other origin, and all API calls, are unchanged.
6. One classifier turns these into "the direct path is unavailable", which no fetcher retries: `421`; `502` with `path_not_ready`, `pin_mismatch` or `stopping`; a failed connection to the gateway; a helper that restarted; and `path` `none` for more than a short grace during a direct session. With `automatic` the app replans with `media_transport=regular`; with `direct_only` it stops and offers a switch to Automatic. Neither lowers the learned bandwidth limit.
7. A `direct_only` device accepts a `regular` plan only on a route its local network connection covers; the desktop has no local route, so it stops and offers the switch. A start or replan replay that answers the terminal `replacement_required` shows no error: after a replan replay the app stops that session and starts a new attempt with a fresh ID; after a start replay it starts a new attempt.
8. The bandwidth test of an enrolled device sends the probe with `regular`, then, when the viewer started the test, with `direct` through the gateway, and returns each `Silo-Connection-Receipt` (at most 2,048 characters, within its two minutes) as `connection_receipt`. It never posts a result without a receipt.
9. Path labels: Direct, Direct (mapped port) and Regular, from the plan's `media_transport` and the helper's `port_mapped`. The desktop has no local route yet, so Local is not shown.
10. The helper is restarted after an unexpected exit, with backoff. It is pinged; one that does not answer within five seconds is ended and restarted. After three failures in ten minutes the app stops using direct until it is started again.

## Playback side (as built)

This section records how the app applies rules 4 to 9. The names are the classes to read.

### Start-up

`App.DirectConnections.cs` builds the parts after the first window is shown, on a worker thread, so neither first paint nor the first API call waits. `DirectEngineLocator` finds the helper:

- **Installed copy.** The registered installation root comes from the process path. The expected SHA-256 is the inventory entry `DirectEngine/SiloPlayer.DirectEngine.exe` in that version's `.silo-owned.json`. The installer and updater write that inventory from the payload they verified. The app reads it through `SideBySideInstallation.ReadInstalledClientFileSha256` and hashes nothing at start-up.
- **Development copy.** The helper is `DirectEngine\SiloPlayer.DirectEngine.exe` beside the app, and the expected hash is the `sha256` member of `DirectEngine\engine.json`.

The file guard checks the hash when the helper starts. A missing helper, record or inventory entry, or a malformed record, writes one line to `direct_connections.txt`. The app then runs exactly as before: there is no service, every decision is regular, and no `media_transport` member is sent.

When the helper is found, the app builds these parts and attaches the routing to the service:

- `DirectEngineHost`
- `DirectConnectionService`, with `playback.connection_path` from `PlaybackConnectionPath` in the saved settings
- `DirectConnectionAuthBinding`
- `DirectConnectionRefetchTriggers`

`DirectMediaRouting` is a singleton that always exists. Closing the main window disposes all of these: triggers, binding, routing, service, then host.

### `media_transport`

`DirectMediaRouting` makes the decisions and `PlaybackManager.Direct.cs` applies them.

- **When the member is sent at all.** Only to a server whose capability read answered a direct-connections document, and only on the server the service follows. Another server never sees the member, because request schemas are closed.
- **Start.** `direct` while `CanStartDirectSession` is true; otherwise `regular`. A `direct_only` start made while the helper is still starting, enrolling or finding its first path waits up to five seconds for that path (`WaitForFirstPathAsync`): the server's own wait of at most 750 ms covers only a path the device already has. `automatic` never waits.
- **Replan of a direct session.** `direct` only while the session is bound to the current gateway generation and that binding is still usable; otherwise `regular`.
- **Replan of a regular session.** A track or quality change asks for `direct` when a start would and the helper has a path of its own, because its media is loaded again anyway. These keep `regular`: a seek (the server keeps the session's value), a subtitle inventory refresh (the loaded file must not be interrupted), a failure recovery, and every later replan of an attempt that lost its direct path. A failure on the regular path is not known to be the path's failure: the desktop has no local route to lose, so it never makes the `regular` to `direct` recovery for which the server keeps the recipe. A `direct_only` device whose regular session fails does ask for `direct`, because regular is not allowed for it.
- **Replay replacement.** A replay that answers `replacement_required` makes a new start. That start asks for what the start rule allows now.
- **Subtitle-off reconcile.** Keeps the transport its start answered.
- **Downloads.** Never ask.

### Binding a plan

When an accepted plan answers `direct`, `PlaybackStartResponse.DirectTransport` holds a `DirectMediaSessionTransport` bound to the current gateway generation. A replan that answers `direct` on the same generation keeps the same object. A seek, re-anchor or track change is a replan of that kind, so it neither enrolls again nor replans the transport. A plan that answers `regular` has no transport and runs byte for byte as before.

A subtitle inventory refresh normally keeps the loaded file. When its plan answers another transport (`PlaybackTransportPlanner.KeepsMediaPath`), the media is loaded again: the loaded file would go on reading through the path the plan just left. When a path is lost after a plan already left it, the accepted plan is loaded; it did not fail.

### One handler for every media fetcher

`DirectMediaSessionTransport.CreateHandler(regular)` returns `DirectMediaHttpHandler`. A request goes to the gateway only when all of these hold:

- the method is `GET` or `HEAD`;
- the URL is `https` with the saved base URL's host and port, and has no user information or fragment;
- the path is inside the saved base URL's path prefix;
- the path is not a control route (`/api/v2/auth`, `direct-connections`, `capabilities`, `system`, `admin`, `users`, `profiles`, `settings`, `/auth/`).

Every other request goes to the fetcher's own handler, unchanged.

For a routed request, while it is sent:

- The URL becomes the origin-form target, with the prefix removed, on the placeholder origin `http://silo-direct-gateway.invalid`.
- The request uses HTTP/1.1 and carries `Silo-Gateway-Token`.
- The pooled connection comes from `DirectConnectionGateway.ConnectAsync`, which checks the pipe's owner and serving process.
- No redirect is followed and nothing else is added. A redirect answer reaches the fetcher without its `Location`, because the app's fetchers follow redirects themselves: it reads as a failed answer and never moves the media off the direct path.

Afterwards the request, and so the response's `RequestMessage`, has its logical URL, version and headers again. One pooled client per gateway generation (`DirectConnectionGatewayClient`) serves every fetcher, so pipe connections are reused. Bodies are streamed with no extra copy.

| Fetcher | Direct session |
|---|---|
| `DirectStreamProxy`/`DirectStreamRelay` (progressive, mpv reads `http://127.0.0.1:<port>/<route token>`) | proxy's `HttpClient` over the handler |
| `HlsProxy` (manifests and segments, mpv reads loopback) | proxy's `HttpClient` over the handler; an unavailable path ends the request with no retry |
| `DirectHttpReader` (`silo-direct://` stream protocol, in process) | reader handler factory over the handler |
| Subtitle sidecars and subtitle-sync reads (`PlayerService`) | per-call `HttpClient` over the handler |
| Attached subtitle fonts (a plan's `font_bundle_url`, `PlayerService`) | per-call `HttpClient` over the handler, only when an ASS/SSA sidecar is drawn. libmpv reads the fonts of an original file from the media itself |
| The parts of a multi-part item | each part is a session of its own: its start asks as any start does, and its media is prepared in the one place all loads share (`PreparePlaybackTransportAsync`) |
| Seek previews, trickplay, artwork, API calls | regular path (not media of the plan) |

libmpv is given only loopback URLs or a `silo-direct://` key, never the remote URL, for a direct session's media. The two local proxies keep their existing protections: a `127.0.0.1` listener that answers only its 128-bit random route token. Nothing new listens on TCP.

### Unavailable

`DirectMediaPathClassifier` is the one classifier. It treats these as "unavailable":

- `421`;
- `502` with `Silo-Gateway-Error` of `path_not_ready`, `pin_mismatch` or `stopping`;
- `DirectConnectionGatewayException` (gateway unreachable, or the pipe served by another process);
- a retired gateway generation;
- the service's `PathUnavailable` event.

These are not "unavailable": `upstream_timeout`, `upstream_failed`, `503 busy` and a `502` without the header. They are ordinary answers.

When something is classified as unavailable:

1. The transport is marked unavailable once.
2. Every later routed request fails at once, without touching the pipe.
3. Fetchers see `DirectMediaPathUnavailableException`. It is neither an `IOException` nor an `HttpRequestException`, so no fetcher retries it.
4. `pin_mismatch` also calls `ReportPinMismatch`.

`PlayerService` then recovers in one of two ways:

- **`automatic`.** One `failure_recovery` replan with `media_transport=regular` at the current position, using classification `direct_path_unavailable`. If HTTPS is down too, delivery retries the same request and ID with bounded backoff. The replan preserves earlier failed recipe keys and the recovery budget without adding the current key. It reports nothing a limit could be learned from: a step-down estimate kept from an earlier lowering is repeated without its source, as on every later replan, and the server records only a sourced one.
- **`direct_only`.** The playback stops with the terminal `direct_connection_unavailable`, shown as "Direct connection unavailable", with a hint to switch to Automatic. The same terminal ends a start or replan that cannot ask for `direct`, and a `regular` plan, on a `direct_only` device. A server known to lack direct connections is the exception: there the setting has no effect. A `direct_only` session never moves to the regular path. The viewer's Retry on that stop starts a fresh attempt, which asks for `direct` again when the path is back; the stopped session's own path is gone for good.

### Buffering quality and the learned limit

A lost path is an outage, not a slow link.

- While the path is down (the transport is lost, or the helper reports `none` during the ten-second grace), waiting playback is an outage for the buffering-quality controller: no stall is counted, no prompt shows and no lowering is sent.
- A lowering decided just before the loss is taken back. One already on its way loses its `observed_rebuffer` source, so the server records nothing.
- A path lost in the middle of a body first looks like an ordinary read failure, and restarts the clean window once. That is the official definition of an outage's start; it can only delay lifting a limit. The next request is classified and not retried.
- The rate measured over a direct plan is reported in its summary, where the server files it under the direct connection. It does not raise the regular connection's reading kept by the app.
- The app sends no reading of its own on a start, so the regular reading never reaches a direct start (the server reads the direct connection's own).

### Bandwidth test

A device enrolled with the server the test runs against runs the paired test.

1. **Regular leg.** The probe request (`media_transport=regular`) reads the bytes over TCP, following a redirect if the server selects a proxy. Requests on the saved base URL name the device with `X-Silo-Device-Id`.
2. **Direct leg.** Only in a test the viewer started. An automatic test never measures the direct path: a stored probe there would cap Auto over Direct, which a playback sample alone does not. The initial authenticated probe GET (`media_transport=direct`) goes through the gateway with `X-Silo-Device-Id` because the API host can serve the bytes itself. The request must match the saved base URL. The app follows no redirect and never refreshes a token through the gateway.

Each result is posted with its `Silo-Connection-Receipt` as `connection_receipt`, at most 2,048 characters.

The regular result needs its receipt:

- If it has none, it is not posted, and the test reports that the result could not be saved.

The direct leg is posted only when all of these hold:

- it was served through the gateway;
- it has a receipt;
- the network did not change.

When the direct leg is not posted, the failure is logged by classification. That happens when the leg was redirected to another origin, answered without a receipt, sent no byte in time, or found the path unavailable. It never fails a test the regular leg already saved, and it is never retried. A `429` on either leg holds the next automatic test.

Without local enrollment the test runs only the regular leg, with no transport query member or added device header on the media hop. It still returns any receipt the host supplies: the server may hold a live lease while the helper restarts or another window owns the enrollment.

### Refetch triggers

`DirectConnectionRefetchTriggers` calls `Refetch` on three events:

- the main window activating, at most once a minute;
- `PowerManager.SystemSuspendStatusChanged` with a resume, at once;
- `NetworkInformation.NetworkStatusChanged`, debounced by three seconds.

The app has no capability invalidation event, so none is forwarded.

### For the settings UI

`PlayerService` exposes these for the settings UI:

- `ConnectionPathLabel` (`Direct`, `Direct (mapped port)` or `Regular`) and the `ConnectionPathLabelChanged` event, raised on any thread;
- `ConnectionPath`;
- `SetConnectionPath(value)`, which saves the value (null for `automatic`) and calls `DirectConnectionService.SetConnectionPath`.

`DirectMediaRouting.DirectOnlyStopped` reports a `direct_only` stop.

### What the interface shows

`DirectConnectionPresentation` holds the wording and the rules; nothing it shows carries a URL, token or other service value.

- **Settings, Connection section.** A "Connection path" row (Automatic, Direct only) and one status line under it, independent of speed-test support. The row appears when the attached service has a capability document for the signed-in server, or while support is unknown and a saved Direct only choice can block playback. It follows `DirectMediaRouting.Changed`. Choosing an option calls `PlayerService.SetConnectionPath`. The catalog description ("Direct only still uses the local network connection...") is not shown, because the desktop has no local route; the row says instead: "Automatic uses a direct connection when one is available and the regular connection otherwise. Direct only never uses the regular connection."
- **Status line.** `Enrolled`: "Direct connection ready". `Starting`, `Enrolling`: "Setting up a direct connection…". `Off` with `disabled`, `not_configured` or `not_allowed`: "Direct connections are not available on this server". `Off` with `insecure_server`: "Direct connections need an https server address". `DeviceLimit`: the catalog's `error.direct_device_limit`. `Off` with `another_instance`: "Another Silo window is using the direct connection". `Unstable`: "The direct connection stopped working. Restart Silo to try again." Anything else: "Direct connection not available".
- **Playback info.** A "Connection" row after "Stream type", valued with `ConnectionPathLabel`, sent as `osc-set-connection-path` with the stream info and again whenever the label or the routing changes. Empty (no row) unless direct connections apply to the server.
- **A `direct_only` stop.** The OSC failure card (after first output) offers "Switch to Automatic" before Retry and Exit; it saves `automatic` and then runs the viewer's retry from the same position. The shell's start error (before first output) has only "Go Back", so there the detail reads "Direct connection unavailable. Change Connection path to Automatic in Settings to use the regular connection."

### What the fetchers send that the gateway does not forward

- `Cache-Control` is dropped. `HlsProxy` playlist reads, subtitle sync and the probe send it. It asks nothing of the server on these routes, and nothing between the helper and the server caches.
- `X-Profile-Id` and `X-Profile-Token`, which the authenticated subtitle-sync read sends, are forwarded: wiring the fetchers showed the gap and the helper's allowlist was extended.

## What is not built

- A local (LAN) route.
- A sandbox for the helper. The pipe gateway was chosen so that one can be added without changing this contract.
- Don't Fragment on Windows in the upstream engine. It limits only what the client sends (requests and acknowledgements), not the media it receives.
- Moving a playing session to a change of the Connection path setting. The setting applies to the next start or replan.
- Checks against a real server: the `media_transport` member and answers, receipts, the `direct_path_unavailable` replan, and `421` from the API host have been checked only against this document and fixtures.
