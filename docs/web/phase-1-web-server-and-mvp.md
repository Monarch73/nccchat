# Phase 1: Web Server Backend & Responsive Chat MVP

## Objective

Add an embedded **HTTP + WebSocket server** (`WebChatServer`, default container port `8080`, optionally behind an `nginx` reverse proxy handling ports `80`/`443`) and a clean, zero-build **responsive web chat UI** (`wwwroot/`, strict **American English `en-US`** with a **Dark / Light mode toggle**) so desktop and mobile users can connect via `https://chat.example.com` (or local HTTP), join `#Lobby` as a Guest or Registered user, see the live user list, and exchange public messages and private whispers seamlessly with Telnet, SSH, and IRC users.

---

## Scope of Phase 1

### Included
- Shared text sanitization helper (`TextSanitizer.cs`) extracted from `IrcMessage.cs` so ANSI/mIRC control stripping is shared between IRC and Web.
- Configuration (`WebSettings` in `AppConfig.cs`, `Web` section in `appsettings.json`, env vars `CHAT_WEB_PORT`, `CHAT_WEB_IDLE_TIMEOUT`, `CHAT_WEB_PING_INTERVAL`, `CHAT_WEB_TRUSTED_PROXIES`).
- Project & Docker updates (`chat.csproj` adds `<FrameworkReference Include="Microsoft.AspNetCore.App" />` and copies `wwwroot/**`; `Dockerfile` switches runtime stage to `mcr.microsoft.com/dotnet/aspnet:10.0` and exposes `8080`; `docker-compose.yml` maps `${CHAT_WEB_PORT:-8080}:8080`).
- `WebProtocol.cs` — `System.Text.Json` DTOs and serializer options (camelCase, bounded payload parsing).
- `WebChatServer.cs` — embedded Kestrel host (dual-stack `[::]` with IPv4 fallback), ASP.NET Core `ForwardedHeadersMiddleware` restricted strictly to configured `TrustedProxies` (`X-Forwarded-For` + `X-Forwarded-Proto`), static `wwwroot/` serving, `GET /api/info`, `GET /healthz`, security headers middleware, and `GET /ws` upgrade endpoint.
- `WebClient.cs` — implements `IChatClient`:
  - `auth` handshake (`guest`, `login`, `register`) with `15s` timeout and recoverable `auth_error` replies.
  - `welcome` state snapshot (`self`, `channels`, `users`, ASCII banner).
  - Live `#Lobby` chat (`say` including `/me`), whispers (`whisper` by slot or nick), mid-session `login`/`register`, `ping`/`pong`, `quit`, and abrupt tab-close cleanup.
  - All 15 `IChatClient` event callbacks wired cleanly to JSON frames (so channel/op events originating from Telnet/SSH/IRC also render cleanly in the web UI from Day 1).
- `wwwroot/` MVP frontend (`index.html`, `style.css`, `app.js`, `favicon.svg`) in **strict American English (`en-US`)**:
  - **Dark / Light mode toggle** accessible on both the login screen and chat header (CSS custom properties, persisted in `localStorage`, defaulting to Dark mode or system preference on first visit).
  - Passive landing/login screen with `Conversation - utility` banner, live online count from `/api/info`, Nickname + optional Password (`Guest` / `Log In` / `Register`), subtle HTTP-only warning when not on HTTPS, and expandable Telnet/SSH/IRC connection details.
  - Responsive chat view: message timeline with timestamps, whisper styling, system event lines, online user list sidebar (slide-over drawer on mobile), click-to-whisper, and clean Disconnect button.

### Deferred to Phase 2
- Interactive channel sidebar actions (create/join/leave/password modal, one-click invite banner).
- Channel OP and Admin action menus (`Kick`, `Give OP`, `Set/Remove Password`, `Drop User`, `Grant Admin`).
- Guest rename (`/nick`), custom speech/whisper verbs (`.ns`/`.nw`), Tab-completion, and opt-in audio/unread notifications.

### Deferred to Phase 3
- Token-bucket flood protection, `MaxPendingConnections`, bounded send-queue backpressure, `Origin` allowlist, auth brute-force guard, and `nginx` + Certbot (`80`/`443`) reverse-proxy deployment.

---

## Detailed Design

### 1. Project & Packaging Updates

#### [chat.csproj](../../chat.csproj)
- Keep `<Project Sdk="Microsoft.NET.Sdk">` and `<OutputType>Exe</OutputType>` (do **not** change SDK to `Microsoft.NET.Sdk.Web` so existing assembly/behavior defaults stay predictable).
- Add the built-in .NET 10 ASP.NET Core shared framework reference (zero external NuGet downloads):
  ```xml
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
  ```
- Copy `wwwroot/**` to output & publish directories:
  ```xml
  <ItemGroup>
    <Content Include="wwwroot\**\*">
      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
      <CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory>
    </Content>
  </ItemGroup>
  ```

#### [Dockerfile](../../Dockerfile) & [docker-compose.yml](../../docker-compose.yml)
- Stage 2 base image: `FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime`
- Add `ENV CHAT_WEB_PORT=8080` and `EXPOSE 9000 2222 6667 6697 8080`.
- In `docker-compose.yml`, add port mapping `"${CHAT_WEB_PORT:-8080}:8080"` and container env `CHAT_WEB_PORT: "8080"` + `CHAT_WEB_TRUSTED_PROXIES: "${CHAT_WEB_TRUSTED_PROXIES:-}"` (when running behind a local `nginx` reverse proxy, bind loopback `-p 127.0.0.1:8080:8080` with `CHAT_WEB_TRUSTED_PROXIES=172.17.0.1,127.0.0.1,::1`).

### 2. Configuration (`AppConfig.cs` & `appsettings.json`)

Add `WebSettings` mirroring `SshSettings` and `IrcSettings`:

```json
"Web": {
  "Port": 8080,
  "PingIntervalSeconds": 30,
  "IdleTimeoutSeconds": 1800,
  "MaxPendingConnections": 32,
  "FloodBurst": 15,
  "FloodLinesPerSecond": 3,
  "TrustedProxies": ""
}
```

| Environment Variable | Fallback Env Var | Default | Description |
| --- | --- | --- | --- |
| `CHAT_WEB_PORT` | `Web__Port` | `8080` (`0`/`off` disables Web) | HTTP listening port inside process/container (4th CLI arg override optional) |
| `CHAT_WEB_PING_INTERVAL` | `Web__PingIntervalSeconds` | `30` | WebSocket keepalive interval in seconds (`min 5`, `0`/`off` disables) |
| `CHAT_WEB_IDLE_TIMEOUT` | `Web__IdleTimeoutSeconds` | `1800` | Inactivity timeout in seconds (`0`/`off` disables) |
| `CHAT_WEB_TRUSTED_PROXIES` | `Web__TrustedProxies` | *(empty — disabled)* | Comma-separated proxy IPs/CIDRs (e.g. `172.17.0.1,127.0.0.1,::1`) allowed to supply `X-Forwarded-For` / `X-Forwarded-Proto`. When empty, forwarded headers are ignored to prevent IP spoofing. |
| `CHAT_WEB_MAX_PENDING` | `Web__MaxPendingConnections` | `32` | Max concurrent unauthenticated WebSocket handshakes (enforced in Phase 3) |
| `CHAT_WEB_FLOOD_BURST` | `Web__FloodBurst` | `15` | Token-bucket burst size (enforced in Phase 3) |
| `CHAT_WEB_FLOOD_RATE` | `Web__FloodLinesPerSecond` | `3` | Token-bucket refill rate msg/sec (enforced in Phase 3) |

### 3. `TextSanitizer.cs` (Shared Sanitization)

Extract `StripAnsi(string)` and `StripIrcFormatting(string)` from `IrcTextSanitizer` in [IrcMessage.cs](../../IrcMessage.cs) into a shared `TextSanitizer.cs` (keeping `IrcTextSanitizer` delegating to it for zero regression):
- **Core → Web:** Strip ANSI CSI/OSC sequences (`\x1b[...`) and control characters `< 0x20` (except printable UTF-8) before serializing into JSON.
- **Web → Core:** Strip `\r`, `\n`, `\0`, and ASCII control characters `< 0x20` (`\x7f`), collapse/trim whitespace where appropriate, and cap message length to `255` characters (matching `TelnetClient.LINEBUFFERLEN`) so Web messages render cleanly on Telnet, SSH, and IRC terminals.

### 4. `WebChatServer.cs` — Embedded Kestrel Lifecycle

- Implements `IDisposable` with `Start()` / `Stop()` matching `SshChatServer` and `IrcChatServer`.
- Builds a minimal `WebApplication` with:
  - Logging suppressed for routine ASP.NET noise (only `Warning` and above, keeping `nccchat`'s clean console log format).
  - Kestrel configured with `options.AddServerHeader = false`, `Limits.MaxRequestHeadersTotalSize = 16 * 1024`, `Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10)`.
  - Dual-stack binding: `options.ListenAnyIP(settings.Port)` (uses `[::]` dual-stack automatically when OS supports IPv6; falls back to `options.Listen(IPAddress.Any, settings.Port)` if `!Socket.OSSupportsIPv6`).
  - `ForwardedHeadersMiddleware` (enabled when `settings.TrustedProxies` is non-empty): clears default loopback-only list and adds each parsed IP/CIDR (`KnownProxies` / `KnownIPNetworks`), sets `ForwardLimit = 1`, `ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto`. Ensures `HttpContext.Connection.RemoteIpAddress` reflects the real browser IP behind `nginx` without trusting arbitrary clients.
  - `UseWebSockets(new WebSocketOptions { KeepAliveInterval = settings.PingInterval })`.
  - Security headers middleware (CSP, `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`).
  - Static files middleware pointing explicitly to `Path.Combine(AppContext.BaseDirectory, "wwwroot")` (with fallback to `Directory.GetCurrentDirectory()/wwwroot`) + `UseDefaultFiles()` for `/`.
  - Endpoints:
    - `GET /healthz` → `200 {"status":"ok"}`
    - `GET /api/info` → queries `Server.GetClientSnapshot()` (active count) and `Server.GetActiveChannelsSnapshot()` (count).
    - `GET /ws` → upgrades WebSocket and hands off to `HandleWebSocketAsync(HttpContext)`.
- Logs startup consistently:
  `Web Chat Server started on [::]:8080 (dual-stack IPv4/IPv6) (idle timeout: 1800s, keepalive: 30s).`
- `Stop()` triggers `app.StopAsync(TimeSpan.FromSeconds(5))` cleanly during `SIGTERM`/`SIGINT` in [Main.cs](../../Main.cs).

### 5. `WebClient.cs` — `IChatClient` Implementation

#### Concurrency & Lock Discipline
- **Outbound send queue:** Uses a bounded `System.Threading.Channels.Channel<string>` (e.g., capacity `256`, `SingleReader = true`) drained by a dedicated `SendLoopAsync` task calling `webSocket.SendAsync(...)`.
  - **Why:** `IChatClient` callbacks (`OnChannelMessage`, etc.) are invoked synchronously from `Server`'s worker thread (`ChatServerMessageLoop`). Enqueueing serialized JSON strings with `TryWrite(...)` makes every callback **100% non-blocking and deadlock-free** even if a mobile browser has stalled TCP!
- **Inbound read loop:** `ReceiveLoopAsync` reads UTF-8 text frames up to `4096` bytes (`endOfMessage` loop), parses JSON via `WebProtocol`, and dispatches mutations through `chatServer.EnqueueAction(...)` — identical to `IrcClient`.
- **Clean teardown:** `Disconnect(reason)` is idempotent (`Interlocked.Exchange(ref disconnected, 1)`), cancels timers, completes the send channel, closes the WebSocket with the appropriate close code (`1000` / `4005` / `4007` / `4009`), and calls `Server.RemoveMe(this, out promotedOp)` + `Server.BroadcastUserLeftChat` + `Server.NotifyPromotedOp(promotedOp)` once.

#### Authentication Rules (`auth` message)
- Validate nick length (`3`–`20`), printable ASCII, no spaces/forbidden characters (reuse consistent nick validation with `IrcFormatting.IsValidIrcNick` or shared `UsernameValidator`), and reject reserved names (`Server.IsReservedUsername`).
- On `Server.EnqueueAction(...)`:
  1. Verify nick availability via `Server.TryClaimUsername(this, nick)` — if taken, send `auth_error` (`nick_in_use`) and keep WebSocket open so the user can pick another nick without reconnecting.
  2. If `mode == "login"`: call `AccountService.TryLogin(...)`; if it fails (wrong password / unknown user), revert `State = ChatClientState.Authenticating`, clear `Username`, and send `auth_error` so the user can retry!
  3. If `mode == "register"`: call `AccountService.TryRegister(...)`; if it fails, revert `State`/`Username` and send `auth_error`.
  4. On success: cancel `15s` auth timer, start idle timer, send `welcome` snapshot, and call `Server.BroadcastUserJoinedChat(this)`.

### 6. `wwwroot/` MVP Frontend Design (Strict American English `en-US`)

- **`index.html` (`lang="en-US"`):** Semantic HTML5 with a persistent Dark/Light theme toggle button and two top-level views toggled via `hidden`:
  1. `#login-view`: Classic ASCII `Conversation - utility` / `* C * H * A * T *` header, live status badge (`X users online · Y channels`), Nickname field, Auth mode tabs (`Guest` | `Log In` | `Register`), Password field (shown for Log In/Register; subtle unencrypted notice only if `location.protocol === 'http:'`), `Enter Chat` submit button, and collapsible *"Also Connect via Telnet, SSH, or IRC"* info card populated from `/api/info`.
  2. `#chat-view`: Top bar (channel name, user count button to toggle mobile user drawer, Dark/Light toggle button, current nick/role badge, `Disconnect` button), main scrollable `#timeline`, `#user-sidebar` listing `(slot) nick` with `[A]`/`[U]`/`[G]`/`[@]` badges, and bottom `#composer` form with text input + `Send` button.
- **`style.css`:** Mobile-first CSS Grid/Flexbox driven by `:root[data-theme="dark"]` and `:root[data-theme="light"]` CSS custom properties:
  - **Dark mode (default):** Deep charcoal background (`#0c1116`), crisp elevated panels (`#141b22`), high-contrast off-white/phosphor text (`#e5edf0`), retro terminal green accent (`#4ade80`), distinct amber/cyan whisper highlights, `#f87171` error/drop accents.
  - **Light mode:** Clean daylight paper background (`#f6f8fa`), white elevated panels (`#ffffff`), dark slate text (`#1f2328`), deep forest-green accent (`#15803d`), warm high-contrast whisper highlights, `#dc2626` error accents.
  - Uses `100dvh` viewport sizing so iOS/Android virtual keyboards don't clip the input bar.
- **`app.js`:** Clean vanilla ES module:
  - Applies saved theme from `localStorage` (`nccchat_theme`: `"dark"` or `"light"`, falling back to `prefers-color-scheme: light` if unset, else `"dark"`) immediately on load with zero flash, and toggles via button click.
  - Fetches `/api/info` on load.
  - Strictly uses `document.createElement` + `textContent` for every chat line, username, and badge (zero `innerHTML` with untrusted content).
  - Auto-selects `wss://` on HTTPS and `ws://` on HTTP (`const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';`).
  - Auto-scrolls timeline only when user is already near the bottom; shows a `"New messages ↓"` pill when scrolled up.
  - Sends periodic `{"type":"ping"}` every `25s` and detects dead connections cleanly with a `"Disconnected — Reconnect"` banner.

---

## Phase 1 Verification Plan

1. **Build:** `dotnet build chat.csproj` succeeds with `0 warnings, 0 errors`; `wwwroot/` copied to output.
2. **HTTP & Static Checks:**
   - `GET /` returns `200 OK`, HTML contains `Conversation - utility`, and security headers (`CSP`, `X-Content-Type-Options`, `X-Frame-Options`) are present.
   - `GET /api/info` returns valid JSON and does **not** increment `Connected clients`.
   - `GET /healthz` returns `200 {"status":"ok"}`.
   - `GET /ws` without Upgrade returns `426`.
3. **Dual-Stack IPv4 + IPv6 WebSocket Checks:**
   - Connect Web client #1 via `ws://127.0.0.1:18080/ws` (`WebV4`) and Web client #2 via `ws://[::1]:18080/ws` (`WebV6`) simultaneously.
   - Verify duplicate IP from `127.0.0.1` receives `error: duplicate_ip` and close code `4001`.
   - Verify cross-transport duplicate IP (Web IPv4 rejected while Telnet IPv4 is connected).
   - **Trusted proxy check:** With `CHAT_WEB_TRUSTED_PROXIES=127.0.0.1,::1`, connect two Web clients from `127.0.0.1` carrying distinct `X-Forwarded-For` headers (`2001:db8::1` and `2001:db8::2`) → both succeed simultaneously; a third with `X-Forwarded-For: 2001:db8::1` is rejected with `4001 duplicate_ip`. With `CHAT_WEB_TRUSTED_PROXIES` empty, `X-Forwarded-For` is ignored (anti-spoofing check).
   - **Theme & UI check:** Verify Dark/Light toggle switches `data-theme`, persists across page reload, and all rendered UI copy is strict American English (`en-US`).
4. **Cross-Transport Live Messaging:**
   - `WebV4` sends channel message → received by `Telnet`, `IRC`, and `WebV6`, and echoed back to `WebV4` (`self: true`).
   - `Telnet` sends ANSI-colored text / `IRC` sends mIRC-colored text → arrives cleanly sanitized on Web (no raw escape codes).
   - `WebV4` sends `<script>alert(1)</script>` → rendered safely as literal text in DOM (`textContent`), never executed.
   - Bidirectional whispers between Web, Telnet (`!<slot>`), and IRC (`/msg`).
   - Account `register` (first user becomes Admin) and `login` via WebSocket, verified against Telnet `.li` / IRC `NickServ`.
5. **Clean Disconnect & Refresh:**
   - Closing WebSocket frees slot & IP immediately; reconnecting from the same IP succeeds cleanly.
   - `SIGTERM` closes active WebSockets with `4009` and exits with code `0`.
