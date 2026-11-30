# Phase 3: Production Hardening & `nginx` Reverse-Proxy Deployment (`80` / `443`)

## Objective

Harden `WebChatServer` and `WebClient` for public-internet traffic, configure an **`nginx` + Certbot reverse proxy** to handle ports **`80` (HTTP → HTTPS redirect + ACME)** and **`443` (HTTPS / `wss://` with Let's Encrypt TLS)** for your domain (e.g. `chat.example.com`), and run full end-to-end verification.

---

## 1. Web Backend Security Hardening

Even behind `nginx`, harden Kestrel and `WebClient` in depth:

### A. Kestrel Connection & Request Guards
- `options.AddServerHeader = false` (do not advertise Kestrel version).
- `Limits.MaxConcurrentConnections = 256` and `Limits.MaxConcurrentUpgradedConnections = 128`.
- `Limits.MaxRequestBodySize = 16 * 1024`, `Limits.MaxRequestHeadersTotalSize = 16 * 1024`, `Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10)`.
- `Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30)`.
- Unknown routes (scanner probes like `/wp-login.php`, `/.env`) return a minimal `404 Not Found` without stack traces or noisy logs.

### B. WebSocket Origin Validation (CSWSH Prevention)
On `GET /ws` upgrade requests:
1. Validate the `Origin` header's host + port against the forwarded `Host` header (case-insensitive, stripping default `:80` / `:443`), or against an optional comma-separated `CHAT_WEB_ALLOWED_ORIGINS` (`Web:AllowedOrigins`) allowlist.
2. Works seamlessly with `https://chat.example.com` → `Host: chat.example.com` through `nginx`.
3. Reject mismatched origins with `403 Forbidden` before allocating any slot or upgrading.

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

## 2. `nginx` + Certbot Reverse Proxy Setup (Ports `80` / `443`)

For public HTTPS/WSS deployments, run `nginx` + Certbot in front of `nccchat` to terminate TLS on port `443`, redirect HTTP on port `80` to HTTPS, and forward the real client IP via `X-Forwarded-For`.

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

## 3. Phase 3 Verification Plan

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
