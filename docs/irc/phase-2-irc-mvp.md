# Phase 2: IRC Transport MVP (`#Lobby`, Whispers & AdiIRC Compatibility)

## Objective

Add a working **IRC server listener** (default TCP port `6667`) so standard IRC clients—specifically **AdiIRC** (as well as mIRC, HexChat, Irssi, WeeChat)—can connect, register, join `#Lobby`, see all Telnet/SSH/IRC users in the nicklist, exchange public messages and private whispers with Telnet/SSH/IRC users, query `LIST`/`NAMES`/`WHO`/`WHOIS`, and disconnect cleanly.

---

## Scope of Phase 2

### Included
- RFC 1459/2812 message parser & serializer (`IrcMessage.cs`).
- TCP IRC listener (`IrcChatServer.cs`) with graceful shutdown (`SIGTERM`/`SIGINT`), 1-connection-per-IP enforcement, and server-full handling.
- `IrcClient.cs` implementing `IChatClient`:
  - Registration handshake: `CAP LS`/`REQ`/`END`, `NICK`, `USER`, welcome burst (`001`–`005`), MOTD (`375`/`372`/`376`).
  - Auto-join `#Lobby` on registration (configurable) + explicit `JOIN #Lobby` and `PART #Lobby`.
  - `PRIVMSG` & `NOTICE` to `#Lobby` (public chat) and to `<nick>` (private whispers, bidirectionally interoperable with Telnet/SSH `!<slot> <msg>`).
  - CTCP `ACTION` (`/me ...`) translation to/from Telnet/SSH.
  - Discovery & UI commands: `NAMES`, `LIST`, `WHO`, `WHOIS`, `TOPIC` (read-only), `MODE #Lobby` (query `324`), `ISON`, `USERHOST`.
  - Liveness & idle management: `PING`/`PONG`, server-initiated `PING` keepalive timer, configurable IRC idle timeout (matching SSH config pattern).
  - Clean disconnect: `QUIT` and abrupt TCP close cleanup (frees slot & IP, broadcasts leave to Telnet/SSH and `QUIT` to IRC).
  - Text sanitization: strip ANSI escape codes on Terminal → IRC output; strip mIRC color/formatting codes on IRC → Terminal output.
- Configuration & Docker wiring (`AppConfig.cs`, `appsettings.json`, `Main.cs`, `Dockerfile`, `docker-compose.yml`, `README.md`).

### Deferred to Phase 3
- Joining/creating custom channels (`JOIN #CustomRoom [key]`).
- Account login/registration via `PASS` and `NickServ`.
- Channel OP/Admin actions (`MODE +o/+k/-k`, `KICK`, `INVITE`, `KILL`, `ChatServ`).

---

## Detailed Design

### 1. `IrcMessage.cs` — Wire Parser & Formatter

- `IrcMessage` record/struct:
  - `string Prefix` (optional)
  - `string Command` (normalized to uppercase ASCII)
  - `string[] Parameters`
- `IrcMessage.TryParse(string rawLine, out IrcMessage message)`:
  - Trim trailing `\r`/`\n`, ignore empty lines.
  - Parse optional `:prefix` token, `command` token, space-separated middle parameters, and optional `:trailing` parameter (everything after ` :`).
- `IrcMessage.Format(string prefix, string command, params string[] args)` + `FormatWithTrailing(...)`:
  - Strips `\r`, `\n`, `\0` from all arguments (prevents CRLF injection!).
  - Enforces 512-byte RFC limit (`\r\n` included) by truncating the trailing parameter cleanly on a UTF-8 rune boundary.
- Helper `IrcTextSanitizer`:
  - `StripAnsiForIrc(string text)`: strips `\x1b[...` CSI sequences and non-printable control chars.
  - `StripIrcFormattingForTerminal(string text)`: strips mIRC color sequences (`\x03[0-9]{1,2}(,[0-9]{1,2})?`), bold (`\x02`), italic (`\x1D`), underline (`\x1F`), reverse (`\x16`), reset (`\x0F`), keeping printable ASCII clean for Telnet/SSH.
- Helper `IrcFormatting`:
  - `ToIrcChannelName(string channelName)` → `#` + sanitized name (`Lobby` → `#Lobby`, spaces → `_`).
  - `IsValidIrcNick(string nick)` → 3–20 printable ASCII, no spaces or `, * ? ! @ . # & :`, not reserved (`NickServ`/`ChatServ`).

### 2. `IrcChatServer.cs` — TCP Listener

Mirrors [SshChatServer.cs](../../SshChatServer.cs) and [Main.cs](../../Main.cs) Telnet accept loop:
- Listens on `IPAddress.Any` + configured IRC port (default `6667`, `0`/`off` disables IRC).
- Accept loop on a dedicated background task/thread with clean `Stop()` / `Dispose()`.
- On accepted `TcpClient`:
  - Extract remote IP; enable `NoDelay = true` and OS TCP keepalive (`KeepAlive = true`).
  - Register atomically via `Server.TryRegisterClient(ip, slot => new IrcClient(tcpClient, chatServer, slot, ircSettings), ...)`.
  - If IP already connected: send `ERROR :Closing Link: You are not allowed to connect multiple times, sorry.\r\n` and close socket.
  - If server full (`ServerFullException`): send `ERROR :Closing Link: Server is full. Please check back later.\r\n` and close socket.
  - Otherwise start `ircClient.Run()` on ThreadPool / Task.

### 3. `IrcClient.cs` — Session State Machine & `IChatClient`

#### Lifecycle & Timers
- **Registration timeout (30s):** One-shot timer started on connect; if client hasn't completed `NICK` + `USER` (+ `CAP END`) within 30s, send `ERROR :Closing Link: Registration timeout` and close. Prevents unauthenticated slowloris sockets from holding IP slots.
- **Read loop:** Async `StreamReader` / buffered line reader over `NetworkStream` (max line buffer 1024 bytes; handles fragmented TCP reads cleanly).
- **Keepalive (`PING`/`PONG`):** Periodic timer (`IrcSettings.PingInterval`, default `60s`):
  - Sends `PING :<serverName>` if no inbound line received recently; tracks unanswered pings and disconnects after 2–3 missed `PONG` replies (frees the IP slot if a client's network drops silently).
- **Idle timeout (optional):** Configured via `Irc:IdleTimeoutSeconds` / `CHAT_IRC_IDLE_TIMEOUT` (default `0` / disabled, or matching SSH). Reset on inbound `PRIVMSG`/`JOIN`/`PART`/commands (not `PONG`), disconnecting cleanly with `ERROR :Closing Link: Idle timeout` when exceeded.
- **Write serialization:** Single `writeLock` around `NetworkStream.Write` (never blocking inside `Server.clientsLock`).

#### Registration Flow
- Track `pendingNick`, `userReceived`, `capNegotiating`.
- When `NICK` arrives before registration:
  - Validate nick (`431`/`432`).
  - Check uniqueness without activating yet, OR claim username atomically only once `NICK` + `USER` + `!capNegotiating` are all satisfied via `Server.TryClaimUsername(this, pendingNick)`:
    - If `TryClaimUsername` fails at completion: send `:nccchat.local 433 * <nick> :Nickname is already in use` and clear `pendingNick` so AdiIRC automatically retries with `<nick>_`!
- Once `TryClaimUsername` succeeds (`State == ChatClientState.Active`, channel `0` = `Lobby`):
  - Cancel registration timeout timer, start `PING` timer (and idle timer if enabled).
  - Send `001`–`005`, MOTD (`375`/`372`/`376`).
  - If `AutoJoinLobby`: send `:{mask} JOIN #Lobby`, `332` topic, `353` names (chunked so no line exceeds 512 bytes!), `366` end of names.
  - Call `Server.BroadcastUserJoinedChat(this)` (skipping self in `OnUserJoinedChat`).

#### Handling `PRIVMSG` (Phase 2)
- Target starts with `#`:
  - Verify target matches user's current channel (`#Lobby` in Phase 2); otherwise reply `404 <nick> <target> :Cannot send to channel` (or `403`).
  - Detect CTCP `ACTION` (`\x01ACTION <text>\x01`): strip `\x01` wrapper and dispatch with `isAction: true`.
  - Ignore other CTCP requests (or reply to `VERSION`/`PING` if targeted at a nick).
  - Sanitize mIRC formatting codes for terminal display and enqueue/dispatch `Server.BroadcastChannelMessage(...)`.
- Target is a nick:
  - Look up active client via `Server.GetClientByName(target)`.
  - If not found: reply `401 <nick> <target> :No such nick/channel`.
  - If target is self: reply `:nccchat.local NOTICE <nick> :Cannot whisper in your own ear.`
  - Otherwise dispatch `Server.SendWhisper(this, target, this.Prefs.GetWhisperText(), cleanText)`.
- In `IrcClient.OnChannelMessage(...)`:
  - **Skip if `ReferenceEquals(sender, this)`** (no self-echo in IRC!).
  - Format `:{senderMask} PRIVMSG #{chan} :{text}` (or `\x01ACTION ...\x01` if `isAction` or custom non-default `verb`!).
- In `IrcClient.OnWhisperReceived(...)`:
  - Format `:{senderMask} PRIVMSG {this.Username} :{text}`.

#### Handling `JOIN` / `PART` in Phase 2
- `JOIN #Lobby` (case-insensitive): if already in `#Lobby` via auto-join, either ignore or resend `353`/`366`; if detached, rejoin `#Lobby`.
- `JOIN #<other>` (Phase 2 placeholder until Phase 3): reply `403 <nick> #<other> :Custom channels are not enabled yet (Phase 3)` or `481`.
- `PART #Lobby`: mark client detached from `#Lobby` (or send `PART #Lobby` acknowledgement).

### 4. Configuration & Docker Wiring

Update [appsettings.json](../../appsettings.json):
```json
{
  "Ssh": {
    "IdleTimeoutSeconds": 1800,
    "KeepaliveIntervalSeconds": 15
  },
  "Irc": {
    "Port": 6667,
    "ServerName": "nccchat.local",
    "AutoJoinLobby": true,
    "PingIntervalSeconds": 60,
    "IdleTimeoutSeconds": 0
  }
}
```

Environment variables (taking precedence over `appsettings.json`):
- `CHAT_IRC_PORT` (default `6667`; `0` / `off` / `disabled` disables IRC; also overridable as 3rd CLI argument `args[2]`).
- `CHAT_IRC_SERVER_NAME` (default `nccchat.local`).
- `CHAT_IRC_IDLE_TIMEOUT` (default `0` / disabled; `Irc__IdleTimeoutSeconds` fallback).
- `CHAT_IRC_PING_INTERVAL` (default `60`; `Irc__PingIntervalSeconds` fallback).

Update [Dockerfile](../../Dockerfile) (`ENV CHAT_IRC_PORT=6667`, `EXPOSE 9000 2222 6667`), [docker-compose.yml](../../docker-compose.yml), and [README.md](../../README.md).

---

## Files Touched in Phase 2

| File | Action |
| --- | --- |
| `IrcMessage.cs` | **Create** — parser, 512-byte safe formatter, ANSI/mIRC sanitizers, nick/channel helpers |
| `IrcChatServer.cs` | **Create** — TCP listener, accept loop, IP/slot registration, shutdown |
| `IrcClient.cs` | **Create** — `IChatClient` implementation, registration, `PING`/`PONG`, `#Lobby` chat, whispers, `NAMES`/`LIST`/`WHO`/`WHOIS`/`QUIT` |
| `AppConfig.cs` | **Modify** — add `IrcSettings` and `LoadIrcSettings()` |
| `appsettings.json` | **Modify** — add `Irc` section |
| `Main.cs` | **Modify** — resolve IRC port, start/stop/dispose `IrcChatServer` |
| `Dockerfile`, `docker-compose.yml`, `README.md` | **Modify** — expose port `6667` and document IRC config |

---

## Acceptance Criteria & Test Plan

### Automated End-to-End Tests
- [ ] **Registration & `CAP`:** Raw TCP client sends `CAP LS 302`, `NICK alice`, `USER alice 0 * :Alice`, `CAP END` → receives `CAP * LS :`, `001`–`005`, MOTD, `JOIN #Lobby`, `353`, `366`.
- [ ] **Nick collision:** Second client trying `NICK alice` receives `433` and can recover by sending `NICK bob`.
- [ ] **Cross-transport `#Lobby` chat:**
  - IRC `alice` sends `PRIVMSG #Lobby :hello from irc` → Telnet & SSH users see `(1) alice says: hello from irc`; IRC `alice` does **not** get echoed back.
  - Telnet `bob` sends `hello from telnet` → IRC `alice` receives `:bob!slot2@nccchat PRIVMSG #Lobby :hello from telnet`.
- [ ] **Bidirectional whispers:**
  - IRC `alice` sends `PRIVMSG bob :psst` → Telnet `bob` receives highlighted whisper.
  - Telnet `bob` sends `!1 secret` → IRC `alice` receives `:bob!slot2@nccchat PRIVMSG alice :secret`.
- [ ] **`NAMES` / `LIST` / `WHO` / `WHOIS`:** Return accurate live state including Telnet/SSH users and their slot numbers.
- [ ] **Keepalive & cleanup:** Server `PING` elicits `PONG`; `QUIT` or abrupt socket close broadcasts leave to Telnet/SSH, `QUIT` to IRC, and immediately frees the IP and slot.

### Manual AdiIRC Verification Checklist
- [ ] Connect AdiIRC to `localhost:6667` with default settings (no special tweaks).
- [ ] Confirm AdiIRC completes handshake without stalling on `CAP`, automatically opens `#Lobby`, and populates the right-hand nicklist with online Telnet/SSH users.
- [ ] Send public messages, `/me waves`, and `/msg <telnetUser> hi` — confirm no duplicate echo and clean formatting on both AdiIRC and Telnet/SSH terminals.
- [ ] Close AdiIRC and verify Telnet/SSH shows `--- (<slot>) <nick> --- (normal exit)` or `(hangup)` and reconnecting works immediately.
