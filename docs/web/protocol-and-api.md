# HTTP API & WebSocket Protocol Specification

This document defines the exact HTTP endpoints, security headers, WebSocket lifecycle, close codes, and JSON message schemas shared between the `nccchat` backend (`WebChatServer` / `WebClient`) and the browser frontend (`wwwroot/app.js`).

---

## 1. HTTP Endpoints

All HTTP endpoints are served by Kestrel inside `WebChatServer` on the configured dual-stack listen port (default `8080`, typically bound to `127.0.0.1:8080` behind `nginx` terminating ports `80` and `443`). All user-facing strings and error messages are in strict **American English (`en-US`)**.

| Method & Path | Purpose | Caching | Notes |
| --- | --- | --- | --- |
| `GET /` | Serves `wwwroot/index.html` | `no-cache` | Passive landing + SPA shell; does **not** allocate a chat slot. |
| `GET /style.css`, `GET /app.js`, `GET /favicon.svg` | Static frontend assets from `wwwroot/` | `public, max-age=300` + `ETag` | Served strictly from `wwwroot/`; directory browsing disabled. |
| `GET /api/info` | Lightweight public server summary for the landing screen | `no-store` | Returns JSON below; never exposes usernames, IPs, or private channel names/passwords. |
| `GET /healthz` | Liveness probe for Docker / monitoring | `no-store` | Returns `200 OK` with `{"status":"ok"}`. |
| `GET /ws` | WebSocket upgrade endpoint (`Upgrade: websocket`) | `no-store` | Upgrades to JSON chat session (`WebClient`). Non-WebSocket requests return `426 Upgrade Required`. |

### `GET /api/info` Response (`200 OK`, `application/json`)

```json
{
  "serverName": "chat.example.com",
  "publicHost": "chat.example.com",
  "version": "1.6.0",
  "onlineUsers": 4,
  "activeChannels": 2,
  "transports": {
    "telnetPort": 23,
    "sshPort": 2222,
    "ircPort": 6667,
    "ircTlsPort": 6697
  }
}
```

> **Note:** `publicHost` is included when `CHAT_WEB_DOMAIN` / `CHAT_WEB_HOSTNAME` / `CHAT_WEB_FQDN` is configured (omitted when unset), and `transports` reflects configured display ports so the landing page's *"Also connect via Telnet / SSH / IRC"* card displays the canonical hostname and active ports automatically.

### Default HTTP Security Headers

Applied to every HTTP response (over HTTPS, `connect-src` tightens to `'self' wss:` and `Strict-Transport-Security` is added when `CHAT_WEB_HSTS` is enabled):

```http
Content-Security-Policy: default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self' wss:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'
Strict-Transport-Security: max-age=31536000
X-Content-Type-Options: nosniff
X-Frame-Options: DENY
Referrer-Policy: no-referrer
Permissions-Policy: camera=(), microphone=(), geolocation=()
```

---

## 2. WebSocket Lifecycle & Close Codes

### Connection Flow

1. Browser connects to `wss://<host>/ws` (when loaded over HTTPS via `nginx`) or `ws://<host>/ws` (when loaded over local HTTP).
2. Server checks:
   - `Origin` header matches the request `Host` (or configured `AllowedOrigins`) — otherwise rejects upgrade with HTTP `403 Forbidden`.
   - `pendingConnections <= MaxPendingConnections` — otherwise rejects with `503 Service Unavailable` / close code `4003`.
3. Server resolves the client IP via `HttpContext.Connection.RemoteIpAddress` (already updated by `ForwardedHeadersMiddleware` when arriving from a configured `CHAT_WEB_TRUSTED_PROXIES` proxy like `nginx`), normalizes it via [NetworkHelper.NormalizeIp](../../NetworkHelper.cs), and calls `Server.TryRegisterClient(ip, slot => new WebClient(...))`.
   - Duplicate IP → sends `{"type":"error","code":"duplicate_ip","message":"You are not allowed to connect multiple times, sorry."}` and closes with **`4001`**.
   - Server full (`ServerFullException`) → sends `{"type":"error","code":"server_full","message":"Server is full. Please check back later."}` and closes with **`4002`**.
4. Server starts a `15s` auth handshake timer and waits for the client's `auth` message.
5. Browser immediately sends `{"type":"auth", ...}` on `ws.onopen`.
6. On successful `Server.TryClaimUsername` (and optional `AccountService.TryLogin` / `TryRegister`):
   - Cancels auth handshake timer; starts heartbeat & idle timers.
   - Sends `welcome` snapshot (self info, active channel, channel list, online user list).
   - Broadcasts `Server.BroadcastUserJoinedChat(this)` to all transports.
7. On clean `quit`, browser tab close, ping/idle timeout, admin drop, or flood disconnect:
   - Immediately calls `Server.RemoveMe(this, out promotedOp)`, broadcasts leave (`Server.BroadcastUserLeftChat`), notifies promoted OP (`Server.NotifyPromotedOp`), and closes the WebSocket cleanly so the IP slot is released without delay.

### Custom WebSocket Close Codes (`4000`–`4099`)

| Close Code | Error `code` | Meaning |
| --- | --- | --- |
| `1000` | — | Normal user quit (`.x` / Disconnect button) |
| `4001` | `duplicate_ip` | IP already has an active Telnet/SSH/IRC/Web connection |
| `4002` | `server_full` | All `999` slots occupied |
| `4003` | `too_many_pending` | Too many concurrent unauthenticated WebSocket handshakes |
| `4004` | `auth_timeout` | Did not complete `auth` within `15s` |
| `4005` | `idle_timeout` | Disconnected due to inactivity timeout |
| `4006` | `flood_disconnect` | Excess flood violation |
| `4007` | `dropped_by_admin` | Disconnected by an Admin (`.du` / `KILL`) |
| `4008` | `protocol_error` | Oversized frame (`> 4096` bytes) or invalid JSON |
| `4009` | `server_shutdown` | Server shutting down (`SIGTERM` / `SIGINT`) |

---

## 3. Shared JSON Object Shapes

### `UserDto`
```json
{
  "slot": 3,
  "nick": "Alice",
  "role": "User",
  "channelNumber": 0,
  "channelName": "Lobby",
  "isChannelOp": false
}
```
- `role`: `"Guest" | "User" | "Admin"`

### `ChannelDto`
```json
{
  "number": 1,
  "name": "RetroRoom",
  "userCount": 2,
  "hasPassword": true
}
```

### Timestamps
Every server event includes `"ts"` in ISO-8601 UTC format (`"2026-11-29T20:15:42.123Z"`), formatted in the browser's local timezone when timestamps are enabled.

---

## 4. Client → Server Messages (JSON)

All inbound frames must be UTF-8 text frames ≤ `4096` bytes containing a JSON object with a `"type"` discriminator. Server enforces line length limits matching `nccchat` (`255` chars for chat/whisper messages, `3`–`20` chars for nicks, `3`–`30` chars for channel names).

### Phase 1 (MVP)

| `type` | Payload Fields | Behavior |
| --- | --- | --- |
| `auth` | `nick` (string), `mode` (`"guest" \| "login" \| "register"`, default `"guest"`), `password` (optional string) | Claims nick (`3`–`20` printable ASCII, no spaces/reserved names). If `mode == "login"`, runs `AccountService.TryLogin`; if `mode == "register"`, runs `AccountService.TryRegister`. On failure (e.g. `nick_in_use`, `wrong_password`), sends `auth_error` without closing so user can fix input! |
| `say` | `text` (string), `isAction` (optional bool, default `false`) | Sends a message to the user's current channel (`Server.BroadcastChannelMessage`). Strips control chars/newlines. |
| `whisper` | `targetSlot` (optional int) OR `targetNick` (optional string), `text` (string) | Sends private whisper via `Server.SendWhisper`. Rejects self-whisper (`Cannot whisper in your own ear.`). |
| `login` | `password` (string) | Logs in an active Guest session via `AccountService.TryLogin`. |
| `register` | `password` (string) | Registers an active Guest session via `AccountService.TryRegister`. |
| `ping` | `id` (optional string/number) | Application heartbeat; server replies `{"type":"pong","id":...}` (does **not** reset idle timeout). |
| `quit` | `reason` (optional string) | Clean disconnect (`1000`). |

### Phase 2 (Channels, Ops, Admin & Preferences)

| `type` | Payload Fields | Behavior |
| --- | --- | --- |
| `channel_create` | `name` (string) | Registered users only. Calls `Server.TryCreateChannel` + `BroadcastChannelCreated`. |
| `channel_join` | `channelNumber` (optional int) OR `channelName` (optional string), `password` (optional string) | Switches active room via `Server.TrySwitchChannel` + `BroadcastUserSwitchedChannel`. Guests may return to `0` (`Lobby`) or see error if trying to enter custom rooms. |
| `channel_leave` | *(none)* | Convenience alias for switching back to channel `0` (`Lobby`). |
| `channel_password` | `password` (string or `null`/empty to remove) | Channel OP only. Calls `Server.TrySetChannelPassword` + `BroadcastChannelPasswordChanged`. |
| `channel_invite` | `targetSlot` (int) | Channel OP only. Sends `OnChannelInvite` to target (including password if set). |
| `channel_kick` | `targetSlot` (int) | Channel OP only. Calls `Server.TryDropUserFromChannel` + `BroadcastUserDroppedFromChannel`. |
| `channel_op` | `targetSlot` (int) | Channel OP only. Calls `Server.TryChangeChannelOp` + `BroadcastChannelOpChanged`. |
| `admin_drop` | `targetSlot` (int) | Admin only. Calls `AccountService.TryDropUser`. |
| `admin_grant` | `username` (string) | Admin only. Calls `AccountService.TryGrantAdmin`. |
| `nick` | `nick` (string) | Guest rename (`Role == Guest`). Calls `Server.TryRenameClient` + `BroadcastUserRenamed`. |
| `prefs` | `sayVerb` (optional string, max 20), `whisperVerb` (optional string, max 20) | Updates `Prefs.SetSayText` / `Prefs.SetWhisperText` (same rules as `.ns` / `.nw`). |
| `refresh_state` | *(none)* | Requests fresh `state_snapshot` (`channels` + `users`). |

---

## 5. Server → Client Events (Mapping All 15 `IChatClient` Callbacks)

| `IChatClient` Callback / Trigger | JSON `type` | Key Fields |
| --- | --- | --- |
| Auth accepted | `welcome` | `self` (`UserDto`), `channels` (`ChannelDto[]`), `users` (`UserDto[]`), `banner` (string), `ts` |
| Auth rejected (recoverable) | `auth_error` | `code` (`"invalid_nick" \| "nick_in_use" \| "wrong_password" \| "unknown_user" \| "already_registered" \| "password_too_short"`), `message`, `ts` |
| `OnChannelMessage` | `message` | `channelNumber`, `channelName`, `sender` (`{slot, nick, role, isChannelOp}`), `verb`, `text`, `isAction`, `self` (bool), `ts` |
| `OnWhisperReceived` | `whisper` | `direction: "in"`, `peer` (`{slot, nick}`), `verb`, `text`, `ts` |
| `OnWhisperSent` | `whisper` | `direction: "out"`, `peer` (`{slot, nick}`), `verb`, `text`, `ts` |
| `OnUserJoinedChat` | `user_joined` | `user` (`UserDto`), `ts` |
| `OnUserLeftChat` | `user_left` | `slot`, `nick`, `reason`, `isNormalExit`, `ts` |
| `OnUserDroppedByAdmin` | `user_dropped` | `slot`, `nick`, `adminSlot`, `adminNick`, `self` (bool), `ts` |
| `OnChannelCreated` | `channel_created` | `creator` (`{slot, nick}`), `oldChannelNumber`, `oldChannelName`, `channel` (`ChannelDto`), `ts` |
| `OnUserSwitchedChannel` | `user_switched_channel` | `slot`, `nick`, `oldChannelNumber`, `oldChannelName`, `newChannelNumber`, `newChannelName`, `ts` |
| `OnUserDroppedFromChannel` | `user_kicked` | `operator` (`{slot, nick}`), `target` (`{slot, nick}`), `oldChannelNumber`, `oldChannelName`, `self` (bool), `ts` |
| `OnChannelOpChanged` | `channel_op_changed` | `previousOpSlot`, `previousOpNick`, `newOpSlot`, `newOpNick`, `channelNumber`, `channelName`, `previousOpLeft`, `ts` |
| `OnChannelPasswordChanged` | `channel_password_changed` | `operatorNick`, `channelNumber`, `channelName`, `hasPassword`, `ts` |
| `OnChannelInvite` | `channel_invite` | `inviterSlot`, `inviterNick`, `channelNumber`, `channelName`, `password` (string or `null`), `ts` |
| `OnUserPromotedToAdmin` | `user_promoted` | `slot`, `nick`, `self` (bool), `ts` |
| `OnUserRenamed` | `user_renamed` | `slot`, `oldNick`, `newNick`, `self` (bool), `ts` |
| `OnSystemNotice` | `system` | `text`, `severity` (`"info" \| "warn" \| "error"`), `ts` |
| Account login/register success | `role_updated` | `role` (`"User" \| "Admin"`), `message`, `ts` |
| Full state sync | `state_snapshot` | `self` (`UserDto`), `channels` (`ChannelDto[]`), `users` (`UserDto[]`), `ts` |
| Heartbeat reply | `pong` | `id`, `ts` |
| Fatal / command error | `error` | `code`, `message`, `ts` |

> **Important:** `channel_invite` only sends `password` to the **invited client** (matching Telnet/SSH `.in` and IRC `INVITE` + `NickServ` notice), never broadcast publicly. Channel lists (`ChannelDto`) only expose the boolean `hasPassword`, never the password string.

---

## 6. Frontend Input Command Shortcuts (Parsed Client-Side → JSON Messages)

To make the web client immediately familiar to both classic NCC BBS users and IRC users, the chat input box parses these shortcuts cleanly into structured JSON messages:

| Input Syntax | Equivalent Classic / IRC | JSON Message Sent |
| --- | --- | --- |
| `!<slot> <msg>` | Telnet/SSH whisper | `whisper` (`targetSlot`, `text`) |
| `/msg <nick> <msg>` or `/w <nick> <msg>` | IRC whisper | `whisper` (`targetNick`, `text`) |
| `/me <action>` | IRC CTCP ACTION | `say` (`text`, `isAction: true`) |
| `.re <pw>` or `/register <pw>` | Register account | `register` (`password`) |
| `.li <pw>` or `/login <pw>` | Log in account | `login` (`password`) |
| `.cr <name>` | Create channel | `channel_create` (`name`) |
| `.c <no>[,<pw>]` or `/join <name\|no> [pw]` | Switch channel | `channel_join` |
| `/part` or `/leave` | Return to Lobby | `channel_leave` |
| `.p <pw>` | Set channel password | `channel_password` (`password`) |
| `.un` | Remove channel password | `channel_password` (`password: ""`) |
| `.in <slot>` or `/invite <nick\|slot>` | Invite user | `channel_invite` |
| `.dc <slot>` or `/kick <nick\|slot>` | Kick user to Lobby | `channel_kick` |
| `.cm <slot>` | Transfer Channel OP | `channel_op` |
| `.ad <user>` | Grant Admin | `admin_grant` |
| `.du <slot>` or `/kill <nick\|slot>` | Drop user (Admin) | `admin_drop` |
| `/nick <newNick>` | Rename Guest | `nick` |
| `.ns <verb>` / `.nw <verb>` | Speech / whisper verbs | `prefs` |
| `.t` | Toggle local timestamps | Client-side UI toggle |
| `.s` / `.h` / `/help` | Show inline status/help | Rendered inline in timeline |
| `.x` / `/quit` | Disconnect | `quit` |
