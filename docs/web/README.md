# HTTP/HTTPS Web Frontend Specification for `nccchat`

This directory contains the architecture, HTTP/WebSocket protocol contract, and phased implementation plan for adding a **Web Frontend** for `nccchat` (served over HTTP/HTTPS via an **`nginx` + Certbot reverse proxy** or directly over HTTP) alongside the existing **Telnet**, **SSH**, and **IRC / IRC-TLS** transports.

## Goals

- Allow anyone with a desktop or mobile web browser to open `https://chat.example.com` (with port `80` handled and redirected to `443` by `nginx`) and chat live with **Telnet**, **SSH**, and **IRC** users in the exact same rooms, whispers, slot numbers (`1`–`999`), and SQLite account database (`chat.db`).
- **Strict American English (`en-US`)** UI throughout, with a built-in **Dark / Light mode toggle** (persisted in `localStorage`).
- Terminate public **port `80` (HTTP)** and **port `443` (HTTPS / `wss://` with Let's Encrypt via Certbot)** in an **`nginx`** reverse proxy, proxying to `nccchat` over loopback (`127.0.0.1:8080`) with verified real client IP forwarding (`X-Forwarded-For` / `X-Forwarded-Proto`).
- Require **zero third-party NuGet packages** and **zero Node.js / npm frontend build steps** (`dotnet build` and `docker build` remain 100% self-contained).
- Keep the existing `IChatClient` / `Server` core clean and untouched (no breaking changes to Telnet, SSH, or IRC).
- Respect `nccchat`'s **one-connection-per-IP** rule cleanly (passive landing page browsing does not claim a chat slot; only active WebSocket sessions do, using the real client IP forwarded by `nginx`).

---

## High-Level Architecture

Like `IrcClient`, the new `WebClient` implements [IChatClient](../../IChatClient.cs) directly, translating structured core events into JSON frames over a persistent WebSocket (`/ws`) and routing user actions through `Server.EnqueueAction(...)`, `Server.Try*`, and [AccountService](../../AccountService.cs).

```mermaid
flowchart TB
    Browser["Desktop / Mobile Browser\nhttps://chat.example.com\n(HTTP :80 -> HTTPS :443 + wss:///ws)"]

    subgraph Host["Linux Host / Reverse Proxy"]
        Nginx["nginx + Certbot\nPublic (:80 & :443 ssl)\nTLS termination + WS upgrade\nX-Forwarded-For: $remote_addr"]

        subgraph Container["nccchat Docker Container (Non-Root)"]
            subgraph Listeners["Network Listeners (Main.cs)"]
                TelnetL["TcpListener :9000\n(TCP :23 / :9000)"]
                SshL["SshChatServer :2222\n(TCP :2222)"]
                IrcL["IrcChatServer :6667 / :6697\n(TCP :6667 / :6697)"]
                WebL["WebChatServer :8080\n(Loopback 127.0.0.1:8080)\nKestrel + ForwardedHeaders + WS"]
            end

            subgraph Sessions["Client Sessions (IChatClient)"]
                TC["TelnetClient\n(Telnet / SSH)"]
                IC["IrcClient\n(IRC / IRC-TLS)"]
                WC["WebClient\n(JSON over WebSocket)"]
            end

            subgraph Core["Shared Chat Core (Server.cs + AccountService.cs)"]
                SV["Server\n- Slot registry (1..999)\n- 1-connection-per-IP\n- Single active channel (0..255)\n- Serialized action queue\n- Structured event dispatcher"]
                DB["UserDB (SQLite)\nPBKDF2 accounts & roles"]
            end
        end
    end

    Browser <-- "HTTP :80 / HTTPS :443 (wss://)" --> Nginx
    Nginx <-- "HTTP/1.1 + WS upgrade\n127.0.0.1:8080" --> WebL
    WebL --> WC
    TelnetL --> TC
    SshL --> TC
    IrcL --> IC
    TC <--> SV
    IC <--> SV
    WC <--> SV
    SV <--> DB
```

---

## Key Architectural Decisions

### 1. Reverse Proxy Architecture: `nginx` + Certbot
- `nginx` hosts a dedicated site (`/etc/nginx/sites-available/nccchat`) for your domain (e.g. `chat.example.com`) listening on ports `80` and `443 ssl`:
  - Port `80` handles Let's Encrypt ACME HTTP-01 challenges (`/.well-known/acme-challenge/`) and redirects normal traffic to `https://chat.example.com`.
  - Port `443` terminates TLS with a trusted Let's Encrypt certificate and proxies HTTP + WebSocket (`/ws`) to `http://127.0.0.1:8080`.
- When running behind `nginx`, publish the container's web port on **loopback only** (`-p 127.0.0.1:8080:8080`), preventing direct external access that would bypass `nginx` TLS and header rewriting.
- **Trusted Proxy Real-IP Forwarding (Day 1 requirement):** Because all proxied connections arrive at the container from the Docker bridge gateway (`172.17.0.1`), `WebChatServer` enables ASP.NET Core `ForwardedHeadersMiddleware` restricted strictly to configured `CHAT_WEB_TRUSTED_PROXIES` (e.g. `172.17.0.1,127.0.0.1,::1`), while `nginx` sets `proxy_set_header X-Forwarded-For $remote_addr;` (overwriting any client-supplied header). Every web visitor's real global IPv6/IPv4 address is preserved for `nccchat`'s 1-connection-per-IP check without allowing IP spoofing.

### 2. Embedded HTTP/WebSocket Stack: Built-in .NET 10 Kestrel
- Uses `<FrameworkReference Include="Microsoft.AspNetCore.App" />` in [chat.csproj](../../chat.csproj) (built-in .NET 10 shared framework; **zero third-party NuGet packages**).
- Switches Stage 2 of [Dockerfile](../../Dockerfile) from `mcr.microsoft.com/dotnet/runtime:10.0` to `mcr.microsoft.com/dotnet/aspnet:10.0` (~25–30 MB delta).
- Provides hardened HTTP/1.1, dual-stack binding (`ListenAnyIP(8080)`), native RFC 6455 WebSockets, `ForwardedHeadersMiddleware`, static file `ETag` caching, and graceful `SIGTERM` shutdown without hand-rolling an HTTP server.
- Standalone users running `nccchat` without a reverse proxy can still publish `-p 80:8080` directly (leaving `CHAT_WEB_TRUSTED_PROXIES` empty by default so `X-Forwarded-For` is ignored unless explicitly enabled).

### 3. UI Language, Themes & Zero-Build Frontend
- **Language:** Strict **American English (`en-US`)** for all UI strings, tooltips, help text, and error messages.
- **Themes:** Built-in **Dark / Light mode toggle** right in the header (accessible on both the login screen and active chat view, persisted in `localStorage`, defaulting to Dark mode or respecting `prefers-color-scheme` on first visit).
- **Stack:** Vanilla HTML5 + CSS3 (CSS custom properties for Dark/Light themes) + ES modules in `wwwroot/` — zero Node.js/npm build chain.
- **XSS safety:** All user-supplied text is rendered strictly via DOM `textContent` (never `innerHTML`), paired with server-side ANSI/mIRC sanitization (`TextSanitizer`) and a strict `Content-Security-Policy` header.

### 4. Passive Landing Page Before WebSocket Registration
- Visiting `https://chat.example.com/` serves the retro **NCC (`Conversation - utility`)** login screen and fetches `GET /api/info` (live online user count, active channel count, server name, Telnet/SSH/IRC connection details) **without opening a WebSocket** and **without claiming a chat slot or IP lock**.
- Only clicking **Enter Chat** opens `wss://chat.example.com/ws` (auto-selected via `location.protocol === 'https:' ? 'wss:' : 'ws:'`) and sends the `auth` payload immediately.

### 5. Single-Channel Model & Transport Interoperability

| Aspect | Behavior |
| --- | --- |
| **Active channel** | Faithful to `nccchat`: each user is in one active channel (`0 = Lobby`, `1..255` custom). Switching channels updates the header and member list immediately. |
| **Self-echo** | Server echoes the sender's own channel message back in canonical order (`self: true`, server UTC timestamp) so timeline ordering matches Telnet/SSH/IRC clients. |
| **Whispers** | Private messages render inline in the timeline with distinct whisper styling plus click-to-whisper from the user list or `!<slot> <msg>` / `/msg <nick> <msg>`. |
| **Browser refresh (F5)** | Server immediately releases the IP slot on WebSocket close/EOF; if a fast reload races teardown (`4001 duplicate_ip`), the UI displays a clear notice and retry button. |

---

## Phased Implementation Roadmap

| Phase | Spec Document | Scope | Deliverable |
| --- | --- | --- | --- |
| **Reference** | [protocol-and-api.md](protocol-and-api.md) | HTTP routes, WebSocket JSON schemas (client & server), close codes, slash/dot command mapping, security headers | Complete backend/frontend contract |
| **Phase 1** | [phase-1-web-server-and-mvp.md](phase-1-web-server-and-mvp.md) | `TextSanitizer.cs`, `WebSettings` (incl. `TrustedProxies`), `WebChatServer.cs` (Kestrel + `ForwardedHeaders`), `WebClient.cs`, `WebProtocol.cs`, Docker updates, responsive `en-US` MVP UI with **Dark / Light mode toggle** | Open via browser or `nginx`, toggle Dark/Light mode, join `#Lobby` as Guest or Registered user, chat & whisper live with Telnet/SSH/IRC with accurate real-IP enforcement |
| **Phase 2** | [phase-2-channels-ops-and-ux.md](phase-2-channels-ops-and-ux.md) | Channel sidebar (create/switch/lock/invite), Channel OP & Admin menus, Guest `/nick`, custom verbs (`.ns`/`.nw`), `<slot>[TAB]` / `<nick>[TAB]` completion, slash/dot commands, opt-in notifications | Full feature parity with Telnet, SSH, and IRC |
| **Phase 3** | [phase-3-hardening-https-and-deploy.md](phase-3-hardening-https-and-deploy.md) | Flood limiting, `MaxPendingConnections`, send-queue backpressure, `Origin`/CSP hardening, auth brute-force guard, `nginx` + Certbot (`80`/`443`) reverse-proxy setup, and live E2E verification | Production HTTPS (`https://chat.example.com`) + `wss://` deployment |

## Suggested Execution Order

1. Implement **Phase 1** and verify locally (both direct HTTP and simulated `X-Forwarded-For` trusted-proxy requests) alongside Telnet, SSH, and IRC.
2. Implement **Phase 2** for full channel, OP, Admin, and classic BBS input parity.
3. Implement **Phase 3** hardening, build & push the Docker image (`monarch75/nccchat`), configure `/etc/nginx/sites-available/nccchat` + Certbot on the host, and verify live over `http://chat.example.com` (redirect) and `https://chat.example.com` (`wss://`).
