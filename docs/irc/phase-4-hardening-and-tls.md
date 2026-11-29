# Phase 4 (Optional): TLS (`6697`), Flood Protection, IRCv3 Extras & Hardening

## Objective

Harden the IRC transport for internet-facing / multi-user deployments and add optional quality-of-life protocol features supported by AdiIRC and modern IRC clients.

> **Status:** Optional follow-up after Phases 1–3 are live and verified. Each item below is independent and can be adopted selectively.

---

## Work Items

### 1. IRC over TLS (Default Port `6697`)

- **Configuration:**
  - `Irc:TlsPort` / `CHAT_IRC_TLS_PORT` (default `0` / disabled; set to `6697` to enable).
  - `Irc:TlsCertPath` / `CHAT_IRC_TLS_CERT_PATH` and `Irc:TlsKeyPath` / `CHAT_IRC_TLS_KEY_PATH` (PEM files, or `.pfx` + optional `CHAT_IRC_TLS_CERT_PASSWORD`).
  - Optional self-signed cert auto-generation persisted in `/data/irc_tls_cert.pem` + `/data/irc_tls_key.pem` (mirroring the SSH host key persistence pattern in [SshChatServer.cs](../../SshChatServer.cs)) when `TlsPort > 0` and no external cert is provided.
- **Implementation:**
  - Reuse `IrcChatServer` / `IrcClient` by passing `Stream` (plain `NetworkStream` on `6667`, or `SslStream` authenticated with `SslProtocols.Tls12 | SslProtocols.Tls13` on `6697` with a 15s TLS handshake timeout).
  - Expose `6697` in [Dockerfile](../../Dockerfile) and [docker-compose.yml](../../docker-compose.yml) when enabled.

### 2. Flood / Rate Limiting & Input Hardening

- **Per-connection token bucket** on `IrcClient`:
  - e.g., burst `10` lines, refill `2` lines/sec (configurable).
  - Exceeding burst delays processing or disconnects with `ERROR :Closing Link: Excess Flood` so a rogue IRC script cannot starve `Server.messageQueue` for Telnet/SSH users.
- **Connection flood guard:**
  - Already partially mitigated by 1-connection-per-IP; add a cap on concurrent *unregistered* sockets (e.g., max 32 pending handshakes) and short 30s registration timeout.
- **Strict line & payload caps:**
  - Reject or split lines > 512 bytes cleanly.
  - Normalize whitespace / strip non-ASCII or control bytes before forwarding to Telnet/SSH (whose ASCII output assumes printable bytes `32..126`).

### 3. Optional IRCv3 Capabilities (`CAP`)

Small, high-value IRCv3 extensions natively supported by AdiIRC:
- **`echo-message`**: If client requests `CAP REQ :echo-message`, echo back the client's own `PRIVMSG`/`NOTICE` so multi-device/bouncer setups confirm delivery.
- **`server-time`**: Prefix outbound lines with `@time=2026-11-29T13:30:00.000Z ` when negotiated.
- **Runtime `NICK <newNick>` changes** *(optional)*:
  - Currently `nccchat` locks username for the lifetime of a session (`.s` & DB login are keyed on `username`).
  - Allowing `NICK` changes for `Guest` users (emitting `:{oldMask} NICK :{newNick}` to IRC and a rename notice to Telnet/SSH) is straightforward; keep `User`/`Admin` locked (or downgrade to `Guest` on nick change) to preserve account identity semantics.

### 4. Operational & Docker Hardening

- Structured startup banner logging active ports and timeouts across all 3 transports (`Telnet`, `SSH`, `IRC` / `IRC-TLS`).
- Ensure `SIGTERM` / `SIGINT` cleanly sends `ERROR :Closing Link: Server shutting down` to all connected IRC clients before closing sockets (so AdiIRC displays a clean shutdown reason instead of a generic socket reset).
- Document AdiIRC connection screenshots/settings (server, port `6667`/`6697`, `PASS` / `NickServ` usage, Docker NAT 1-IP note) in [README.md](../../README.md).

---

## Acceptance Criteria

- [ ] AdiIRC connects over TLS (`+6697`) with TLS 1.2/1.3, validates certificate (or accepts self-signed), and chats normally.
- [ ] Rapid flood script triggers rate limiting without stalling other Telnet/SSH/IRC sessions.
- [ ] Graceful `docker stop nccchat` delivers `ERROR :Closing Link: Server shutting down` to connected IRC clients within 1 second.
- [ ] Optional `CAP REQ :echo-message server-time` negotiates `ACK` cleanly and formats `@time=...` tags per IRCv3 spec.
