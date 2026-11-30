# Phase 3: Production Hardening & Let's Encrypt HTTPS Deployment (`80` / `443`)

## Objective

Harden `WebChatServer` and `WebClient` for public-internet traffic, integrate a lightweight **Caddy (`caddy:2-alpine`) Let's Encrypt HTTPS frontend** (via [docker-compose.https.yml](../../docker-compose.https.yml)) with a configurable website domain and hostname (`CHAT_WEB_DOMAIN` / `CHAT_WEB_HOSTNAME` / `CHAT_WEB_FQDN`) persisting certificates in the shared `nccchat_data` volume, document native Linux IPv6 real-IP preservation (`network_mode: host`) as well as manual host `nginx` + Certbot deployment, and run end-to-end verification.

---

## 1. Web Backend Security Hardening

Even behind `nginx`, harden Kestrel and `WebClient` in depth:

### A. Kestrel Connection & Request Guards
- `options.AddServerHeader = false` (do not advertise Kestrel version).
- `Limits.MaxConcurrentConnections = 256` and `Limits.MaxConcurrentUpgradedConnections = 128`.
- `Limits.MaxRequestBodySize = 16 * 1024`, `Limits.MaxRequestHeadersTotalSize = 16 * 1024`, `Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10)`.
- `Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30)`.
- Unknown routes (scanner probes like `/wp-login.php`, `/.env`) return a minimal `404 Not Found` without stack traces or noisy logs.

### B. WebSocket Origin Validation, HSTS & Canonical Host Enforcement
- **Origin validation (CSWSH prevention)** on `GET /ws` upgrade requests:
  1. Validate the `Origin` header's host + port against the forwarded `Host` header (case-insensitive, stripping default `:80` / `:443`), or against an optional comma-separated `CHAT_WEB_ALLOWED_ORIGINS` (`Web:AllowedOrigins`) allowlist.
  2. When the request arrives over HTTPS (`context.Request.IsHttps`, including via trusted `X-Forwarded-Proto: https`), require `https://` origin schemes (blocking `http://` → `wss://` downgrades), emit `Strict-Transport-Security: max-age=31536000` (configurable via `CHAT_WEB_HSTS`), and tighten CSP `connect-src` to `'self' wss:`.
  3. Reject mismatched origins with `403 Forbidden` before allocating any slot or upgrading.
- **Canonical Host enforcement (`CHAT_WEB_ENFORCE_HOST`):**
  - When enabled alongside a configured public host (`CHAT_WEB_DOMAIN` + `CHAT_WEB_HOSTNAME` or `CHAT_WEB_FQDN`), rejects requests with mismatched `Host` headers (`421 Misdirected Request`), while exempting loopback `GET /healthz` probes.
- **Dual-stack trusted proxy CIDR matching:**
  - `TrustedProxies` automatically registers IPv4-mapped IPv6 equivalents for both single IPv4 addresses (`::ffff:a.b.c.d`) and IPv4 CIDRs (`::ffff:a.b.c.d/<96+prefix>`) so `ForwardedHeadersMiddleware` works reliably on Kestrel's dual-stack socket.

### C. Pending Handshake Cap (`MaxPendingConnections`)
Mirror [IrcChatServer.cs](../../IrcChatServer.cs):
- Track `pendingConnections` with `Interlocked.Increment` / `Interlocked.Decrement` (single-release delegate).
- Reject connections above `settings.MaxPendingConnections` (default `32`) immediately with `503 Service Unavailable` / WS close `4003`.
- Enforce the `15s` auth handshake timeout (`4004`) so idle unauthenticated WebSockets cannot hold slots.

### D. Per-Client Flood Protection & Send-Queue Backpressure
- **Inbound token bucket** (mirroring [IrcClient.cs](../../IrcClient.cs)):
  - Burst: `settings.FloodBurst` (default `15`), Refill: `settings.FloodLinesPerSecond` (default `3` msg/s; `0`/`off` disables).
  - Applies to chat/whisper/channel/auth frames (excludes `ping` heartbeats, which enforce a `1s` min interval).
  - First breach sends `{"type":"system","severity":"warn","text":"Flood limit exceeded. Please slow down."}`; sustained debt (`< -5.0`) disconnects with `4006` (`flood_disconnect`).
- **Inbound frame size cap:** Reject any WebSocket message `> 4096` bytes with `4008` (`protocol_error`).
- **Outbound backpressure:** Bounded `Channel<string>` (capacity `256`); if `TryWrite` fails for a stalled client, trigger async `Disconnect("Send queue overflow")` so one slow browser never blocks `Server`.

### E. Auth Brute-Force Mitigation
- Cap failed `login` attempts at `5` per WebSocket session (with brief delay on failure and disconnect on repeated failures), keeping error messages identical to `AccountService`.

---

## 2. Integrated Caddy Let's Encrypt HTTPS Frontend (Recommended)

The repository includes an integrated, lightweight **`caddy:2-alpine`** reverse-proxy overlay ([docker-compose.https.yml](../../docker-compose.https.yml), [https/Caddyfile](../../https/Caddyfile), [https/entrypoint.sh](../../https/entrypoint.sh), and [.env.https.example](../../.env.https.example)) that automatically provisions and renews Let's Encrypt TLS certificates, redirects `:80` → `:443`, proxies `wss://` WebSockets transparently, strips untrusted client `X-Forwarded-For` headers by default, and shares the **same `nccchat_data` volume** as `nccchat`.

### Shared Volume Layout (`nccchat_data` mounted at `/data`)
Both `nccchat` and `caddy` mount `nccchat_data:/data` with clean separation and no filename collisions:
- `/data/chat.db`, `/data/ssh_host_*_key.pem`, `/data/irc_tls_*.pem` — managed by `nccchat`
- `/data/caddy/` (`XDG_DATA_HOME=/data`) — Let's Encrypt certificates, ACME account keys, and OCSP staples managed by Caddy
- `/data/caddy-config/` (`XDG_CONFIG_HOME=/data/caddy-config`) — Caddy autosave runtime state

### Step A — Configure Domain & Hostname (`.env`)
Copy [.env.https.example](../../.env.https.example) to `.env` and configure your domain and hostname:

```bash
cp .env.https.example .env
```

```env
# Served at https://chat.example.com
# (Leave CHAT_WEB_HOSTNAME empty or "@" to serve apex https://example.com)
CHAT_WEB_DOMAIN=example.com
CHAT_WEB_HOSTNAME=chat

# Optional full FQDN override (takes precedence over hostname + domain):
# CHAT_WEB_FQDN=chat.example.com

# Optional Let's Encrypt contact email:
CHAT_ACME_EMAIL=admin@example.com

# Optional: test with Let's Encrypt Staging first to avoid production rate limits:
# CHAT_ACME_CA=https://acme-staging-v02.api.letsencrypt.org/directory
```

### Step B — Start with Default Isolated Bridge Network (Linux, macOS, Windows)
Ensure DNS `A` (and `AAAA`) points your hostname to the server and ports `80/tcp`, `443/tcp`, and `443/udp` (HTTP/3) are reachable:

```bash
docker compose -f docker-compose.yml -f docker-compose.https.yml up -d
```

- `nccchat` does **not** publish port `8080` on the host; Caddy reaches `http://nccchat:8080` exclusively over the dedicated `nccchat_web` bridge network from its pinned IP (`172.29.0.2`), which `nccchat` trusts via `CHAT_WEB_TRUSTED_PROXIES`.
- `nccchat` reports the configured `publicHost` in `GET /api/info` (so the web landing page shows your real domain for Telnet, SSH, and IRC) and enforces canonical `Host` validation + HSTS.

### Step C — Linux Native IPv6 Real-IP Preservation (`network_mode: host`)
Because `nccchat` enforces **one active connection per client IP**, serving visitors over IPv6 (`AAAA` DNS records) through Docker's default IPv4 bridge network causes `docker-proxy` to SNAT incoming IPv6 connections to the bridge gateway IP — making distinct IPv6 visitors collide with `4001 duplicate_ip`.

On Linux hosts with public IPv6 connectivity, add a local override file **`docker-compose.https-host.yml`** so Caddy binds host `:80` and `:443` natively on both IPv4 and IPv6 and forwards real client IPv4/IPv6 addresses to `nccchat` over loopback (`127.0.0.1:8080`):

```yaml
# docker-compose.https-host.yml — Linux-only override for native IPv4 + IPv6 client IPs
services:
  nccchat:
    # Bind web port on loopback ONLY so external traffic cannot bypass Caddy
    ports: !override
      - "${CHAT_PORT:-9000}:9000"
      - "${CHAT_SSH_PORT:-2222}:2222"
      - "${CHAT_IRC_PORT:-6667}:6667"
      - "${CHAT_IRC_TLS_PORT:-6697}:6697"
      - "127.0.0.1:${CHAT_WEB_PORT:-8080}:8080"
    environment:
      # Safe because port 8080 is bound to 127.0.0.1 only (unreachable externally)
      CHAT_WEB_TRUSTED_PROXIES: "${CHAT_WEB_TRUSTED_PROXIES:-172.16.0.0/12,127.0.0.1,::1}"

  caddy:
    network_mode: host
    ports: !reset []
    networks: !reset {}
    environment:
      CHAT_UPSTREAM: "127.0.0.1:${CHAT_WEB_PORT:-8080}"
```

Start with all three compose files layered:

```bash
docker compose -f docker-compose.yml -f docker-compose.https.yml -f docker-compose.https-host.yml up -d
```

> **Security note:** In `network_mode: host`, `caddy` still runs with `cap_drop: [ALL]` and `cap_add: [NET_BIND_SERVICE, DAC_OVERRIDE]`, shares the same `nccchat_data:/data` volume, and strips any client-supplied `X-Forwarded-For` header before forwarding the true remote IPv4/IPv6 address to `127.0.0.1:8080`.

---

## 3. Alternative: Manual Host `nginx` + Certbot Reverse Proxy (`80` / `443`)

If your server already runs a shared host-level `nginx` instance managing multiple websites, you can alternatively proxy to `nccchat` directly over loopback:

### Step A — Container Binding Behind Reverse Proxy
Bind the web port **loopback-only** (`127.0.0.1:8080:8080`) so only local `nginx` can reach Kestrel, and pass `CHAT_WEB_TRUSTED_PROXIES=172.17.0.1,127.0.0.1,::1` (adjust the Docker bridge gateway IP if your host uses a custom bridge subnet):

```bash
docker run -d --name nccchat --restart always \
  -e CHAT_WEB_PORT=8080 \
  -e CHAT_WEB_TRUSTED_PROXIES="172.17.0.1,127.0.0.1,::1" \
  -p '127.0.0.1:8080:8080' \
  -p '9000:9000' \
  -p '2222:2222' \
  -p '6667:6667' \
  -p '6697:6697' \
  -v nccchat_data:/data \
  monarch75/nccchat:latest
```

### Step B — Initial `nginx` Site Config (`/etc/nginx/sites-available/nccchat`)
First create the HTTP (`:80`) site so Certbot can complete the Let's Encrypt HTTP-01 challenge on `chat.example.com`, then let Certbot wire TLS on `:443`:

```nginx
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

server {
    server_name chat.example.com;

    listen 80;
    listen [::]:80;

    location /ws {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_buffering off;
        proxy_read_timeout 86400s;
        proxy_send_timeout 86400s;
    }

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
    }
}
```

> **Security detail:** Using `proxy_set_header X-Forwarded-For $remote_addr;` (instead of `$proxy_add_x_forwarded_for`) guarantees that any client-supplied `X-Forwarded-For` header is overwritten by `nginx`, preventing IP spoofing against `nccchat`'s 1-connection-per-IP check.

### Step C — Issue Trusted Let's Encrypt Certificate with Certbot
1. Ensure your firewall/router allows inbound **TCP `80` and `443`** to the reverse proxy host and that DNS `A`/`AAAA` records point `chat.example.com` to it.
2. Enable the site and test config:
   ```bash
   ln -s /etc/nginx/sites-available/nccchat /etc/nginx/sites-enabled/nccchat
   nginx -t && systemctl reload nginx
   ```
3. Run Certbot to obtain the certificate and configure port `443 ssl` + automatic `80 -> 443` redirect:
   ```bash
   certbot --nginx -d chat.example.com
   ```
4. Verify Certbot added the `listen 443 ssl;` / `listen [::]:443 ssl;` directives and `ssl_certificate /etc/letsencrypt/live/chat.example.com/fullchain.pem;`.
5. **Optional future bonus:** Because Certbot auto-renews `/etc/letsencrypt/live/chat.example.com/`, that same trusted certificate can later also be mounted read-only into `nccchat` for IRC TLS (`6697`) so IRC clients no longer see a self-signed certificate prompt!

---

## 4. Phase 3 Verification Plan

1. **Flood & Oversized Frame Tests:**
   - Send 25 rapid `say` frames over WebSocket → receives flood warning, then disconnects with `4006`; IP slot released cleanly.
   - Send a `5000`-byte frame → disconnects with `4008`.
2. **Pending Cap & Auth Timeout Tests:**
   - Open `MaxPendingConnections + 1` unauthenticated WebSockets → excess rejected with `503`/`4003`.
   - Open WebSocket without sending `auth` → disconnected after `15s` with `4004`.
3. **Origin, Proxy & Security Header Tests:**
   - Upgrade `/ws` with `Origin: https://evil.example` → rejected with `403 Forbidden`.
   - Upgrade `/ws` with `Origin: https://chat.example.com` + `Host: chat.example.com` via `nginx` → succeeds.
   - Verify `Content-Security-Policy`, `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, and no `Server: Kestrel` header.
   - Verify two distinct remote browsers through `nginx` can connect simultaneously (confirming `X-Forwarded-For` real-IP forwarding works and they do **not** collide on `172.17.0.1`), while two tabs from the same IP correctly trigger `4001 duplicate_ip`.
4. **Live `nginx` HTTPS / `wss://` Smoke Test:**
   - `http://chat.example.com` returns `301` → `https://chat.example.com`.
   - `https://chat.example.com` loads with valid Let's Encrypt certificate, Dark/Light toggle works, strict American English copy verified, `wss://chat.example.com/ws` connects and chats live with IRC (TLS) and Telnet/SSH clients.
