# IRC Protocol Mapping & Wire Contract

This specification defines the exact IRC wire format (RFC 1459 / RFC 2812 with practical compatibility for **AdiIRC**, mIRC, HexChat, Irssi, and WeeChat) and how every `nccchat` concept maps onto IRC.

---

## 1. Wire Format & Framing

- **Encoding:** UTF-8 on decode (gracefully replacing invalid sequences), ASCII/UTF-8 on encode; reject/strip `\r`, `\n`, and `\0` from all parameters.
- **Line terminator:** `\r\n` (accept lone `\n` defensively on input).
- **Maximum line length:** Enforce RFC 1459 limit of **512 bytes** including `\r\n` on outbound lines (truncate trailing message payload safely if needed) and cap inbound line buffers (e.g., 1024 bytes max before rejecting/truncating) to prevent memory abuse.
- **Message grammar:**
  ```text
  [:prefix ]COMMAND[ param1 param2 ...][ :trailing parameter]\r\n
  ```
- **Server name:** Configurable (`Irc:ServerName` / `CHAT_IRC_SERVER_NAME`), default `nccchat.local` (must be a valid hostname token without spaces).
- **User hostmask format:**
  ```text
  <username>!slot<slotNumber>@nccchat
  ```
  - Example: `alice!slot1@nccchat`
  - Privacy note: Do **not** expose raw client IP addresses to other users in hostmasks; use the constant virtual host `nccchat` (or `user.nccchat`).
  - Including `slot<N>` in the ident (`user`) field lets IRC users see each user's `nccchat` slot number in `WHO` / `WHOIS` / message prefixes if needed.

---

## 2. Nickname & Channel Name Normalization

### Nicknames
- Must satisfy `nccchat`'s username rules (3–20 printable ASCII characters, no spaces) **and** IRC nickname rules:
  - Must not start with `#`, `&`, `:`, `-`, or digits `0`–`9`?
  - Note: Existing Telnet/SSH users may already have nicknames containing characters like digits at start or symbols. Policy:
    - **IRC-originated `NICK`:** Enforce 3–20 printable ASCII chars, no spaces, and disallow IRC delimiter characters (`,`, `*`, `?`, `!`, `@`, `.`, `#`, `&`, `:`). Return `432 ERR_ERRONEUSNICKNAME` if invalid.
    - **Case-insensitivity:** Matches `Server.TryClaimUsername` (`StringComparison.OrdinalIgnoreCase`).
    - **Reserved virtual nicks:** Reserve `NickServ` and `ChatServ` (case-insensitive) so clients cannot claim them and `/msg NickServ ...` always routes to the built-in service.

### Channel Names
- `nccchat` channel `0` (`Lobby`) ↔ IRC `#Lobby`.
- Custom `nccchat` channels (`1..255`, max 30 chars) ↔ `#<ircSafeName>`:
  - Convert any spaces in `nccchat` channel names to `_`, strip `,` and control chars (`<= 0x20`, `0x7F`), and prefix with `#`.
  - When an IRC user runs `JOIN #Retro_Room`, strip leading `#` to obtain `Retro_Room` (max 30 chars, matching `.cr`).
  - Lookup is case-insensitive (`#lobby`, `#LOBBY`, `#Lobby` all resolve to channel `0`).
  - Reject invalid IRC channel names (missing `#`, containing spaces/commas/control chars, or length `< 2`) with `403 ERR_NOSUCHCHANNEL` or `476 ERR_BADCHANMASK`.

---

## 3. Registration Handshake (AdiIRC Compatibility)

When an IRC client connects, AdiIRC typically sends `CAP LS 302`, `PASS` (optional), `NICK`, and `USER` immediately:

1. **`CAP LS [version]`**:
   - Phase 2–3: Reply `:nccchat.local CAP * LS :` (empty capability list; tells AdiIRC we don't require IRCv3 extensions so it proceeds immediately without stalling).
   - Phase 4 (optional): Advertise supported capabilities (e.g., `echo-message server-time`).
2. **`CAP REQ ...`**: Reply `CAP * NAK :<requested>` (or `ACK` in Phase 4).
3. **`CAP END`**: Marks capability negotiation complete; if `NICK` and `USER` are already received, complete registration immediately.
4. **`PASS <password>`** *(optional, must arrive before registration completes)*:
   - Stash password; once `NICK` is claimed, automatically attempt `UserDB` login against `<nick>` (same logic as `.li <password>`).
   - If password is wrong for a registered account: send `464 ERR_PASSWDMISMATCH` (or disconnect / stay guest with a `NickServ` `NOTICE` — recommend sending `NOTICE` + staying `GUEST` unless strict mode is enabled, or rejecting with `464`; Phase 3 spec details this).
5. **`NICK <nick>`**:
   - Validate syntax (`431 ERR_NONICKNAMEGIVEN`, `432 ERR_ERRONEUSNICKNAME`).
   - Check collision against active sessions via `Server.TryClaimUsername` (`433 ERR_NICKNAMEINUSE`).
   - Note: While unregistered, do not broadcast join yet; wait until `NICK` + `USER` (and `CAP END` if `CAP` was started) are all received.
6. **`USER <user> <mode> <unused> :<realname>`**:
   - Validate 4 params (`461 ERR_NEEDMOREPARAMS`).
7. **On Registration Complete**, emit in order:
   ```text
   :nccchat.local 001 <nick> :Welcome to the NCC Retro Chat Network <nick>!slot<N>@nccchat
   :nccchat.local 002 <nick> :Your host is nccchat.local, running nccchat V1.5
   :nccchat.local 003 <nick> :This server was created <startTimeUtc>
   :nccchat.local 004 <nick> nccchat.local nccchat-1.5 o ok
   :nccchat.local 005 <nick> CHANTYPES=# PREFIX=(o)@ CHANMODES=,k,, CHANNELLEN=31 NICKLEN=20 CASEMAPPING=ascii NETWORK=nccchat :are supported by this server
   :nccchat.local 375 <nick> :- nccchat.local Message of the day -
   :nccchat.local 372 <nick> :-           Conversation - utility (* C * H * A * T *)
   :nccchat.local 372 <nick> :-   Type /msg NickServ HELP for account & channel commands.
   :nccchat.local 376 <nick> :End of /MOTD command.
   ```
   - Broadcast `OnUserConnected` to all sessions (Telnet/SSH sees `+++ (<N>) <nick> +++`; IRC users in `#Lobby` see `:<nick>!slot<N>@nccchat JOIN #Lobby`).
   - If `AutoJoinLobby` is enabled (default `true`): send `:<nick>!slot<N>@nccchat JOIN #Lobby`, `332`/`331`, `353` (`RPL_NAMREPLY`), and `366` (`RPL_ENDOFNAMES`) so AdiIRC immediately opens the `#Lobby` tab with all online users populated.

---

## 4. Command Support Matrix

| Command | Phase | Behavior | Replies / Errors |
| --- | --- | --- | --- |
| `CAP` | 2 | Minimal `LS`/`END` negotiation (`NAK` unknown caps) | `CAP * LS :`, `CAP * NAK :...` |
| `PASS` | 3 | Pre-registration account password (`.li`) | `NOTICE` / `464` |
| `NICK` | 2 | Claim initial nick (Phase 4: optional runtime nick change) | `431`, `432`, `433` |
| `USER` | 2 | Complete client registration | `461`, `462` |
| `PING` | 2 | Reply `:nccchat.local PONG nccchat.local :<token>` | `PONG` |
| `PONG` | 2 | Reset keepalive missed-probe counter | *(none)* |
| `QUIT` | 2 | Graceful disconnect, broadcast exit | `ERROR :Closing Link` |
| `PRIVMSG` | 2 | Channel message (`#chan`), whisper (`nick`), CTCP `ACTION` (`/me`), or `NickServ`/`ChatServ` | `401`, `404`, `411`, `412` |
| `NOTICE` | 2 | Direct or channel notice (never auto-reply to avoid loops) | *(silent on error per RFC)* |
| `JOIN` | 2 (`#Lobby`), 3 (all) | Join existing channel (`.c`) or create new one (`.cr`); auto-`PART` previous channel | `JOIN`, `332`/`331`, `353`, `366`, `403`, `471`, `475`, `481` |
| `PART` | 2 (`#Lobby`), 3 (all) | Leave custom channel back to `#Lobby` (or detach if leaving `#Lobby`) | `PART`, `403`, `442` |
| `NAMES` | 2 | List members of channel (prefix `@` for Channel OP) | `353`, `366` |
| `LIST` | 2 | List active channels (`#Lobby` + active `1..255`), user count, `[+k]` indicator | `321`, `322`, `323` |
| `WHO` | 2 | Return members of channel or single nick (with `H` / `H@` flags) | `352`, `315` |
| `WHOIS` | 2 | Show user's nick, `slot<N>`, role (`Guest`/`User`/`Admin`), current channel | `311`, `312`, `313` (if Admin), `319`, `318`, `401` |
| `TOPIC` | 2 (read-only) | Show channel header (e.g. `Channel (0) Lobby` or `Channel (3) Retro [protected]`) | `332` / `331`, `482` on set |
| `MODE` | 2 (query), 3 (set) | Query: `324` (`+` or `+k`). Set (OP only): `+o <nick>` (`.cm`), `+k <pw>` (`.p`), `-k` (`.un`) | `324`, `MODE`, `441`, `472`, `482` |
| `KICK` | 3 | Channel OP kicks user back to `#Lobby` (`.dc`) | `KICK`, `JOIN #Lobby` (for kicked IRC user), `441`, `442`, `482` |
| `INVITE` | 3 | Channel OP invites user to current channel, including password if set (`.in`) | `341`, `INVITE` + `NOTICE`, `401`, `443`, `482` |
| `KILL` | 3 | Admin drops user from server (`.du`) | `QUIT`, `401`, `481` |
| `ISON` | 2 | Return online subset of requested nicks (used by AdiIRC notify list) | `303` |
| `USERHOST` | 2 | Return hostmask for requested nicks | `302` |
| Unknown cmd | 2 | Reply `421 <nick> <cmd> :Unknown command` | `421` |

---

## 5. Cross-Transport Event Translation Matrix

Every event dispatched by `Server` produces transport-appropriate output for **both** terminal (`TelnetClient`) and IRC (`IrcClient`) sessions:

| Core Event | Telnet / SSH Output | IRC Output |
| --- | --- | --- |
| **Channel message** (`sender`, `ch`, `verb`, `text`) | To all in `ch` (incl. sender): `({slot}) {user} {verb}: {text}\r\n` | To all in `ch` **except sender**: if `verb == "says"` → `:{mask} PRIVMSG #{ch} :{text}`; if custom verb (e.g. `shouts`) → `:{mask} PRIVMSG #{ch} :\x01ACTION {verb}: {text}\x01` (or `PRIVMSG` with `[verb]`) |
| **IRC `/me` (CTCP `ACTION`)** | To all in `ch`: `({slot}) {user} {actionText}\r\n` (or `* ({slot}) {user} {actionText}\r\n`) | To all in `ch` except sender: `:{mask} PRIVMSG #{ch} :\x01ACTION {actionText}\x01` |
| **Whisper / PM** (`sender`, `target`, `verb`, `text`) | Highlighted interrupt to `target` + confirmation to `sender` | To `target`: `:{mask} PRIVMSG {targetNick} :{text}` (none back to IRC sender) |
| **User joins chat (Lobby)** | Broadcast all: `+++ ({slot}) {user} +++\r\n` | To IRC users in `#Lobby` (excl. if already sent): `:{mask} JOIN #Lobby` |
| **User exits normally** | Broadcast all: `--- ({slot}) {user} --- (normal exit)\r\n` | To IRC users sharing a channel (or all IRC users): `:{mask} QUIT :Normal exit` |
| **User disconnects / timeout** | Broadcast all: `--- ({slot}) {user} --- (hangup)\r\n` | `:{mask} QUIT :Connection closed` (or `:Idle timeout`) |
| **User creates channel** | Broadcast all: `User ({slot}) {user} creates channel \`({no}) {name}\`\r\n` | Old channel IRC users: `:{mask} PART #{old}`. Creator (if IRC): `:{mask} PART #{old}` + `:{mask} JOIN #{new}` + `353`/`366` + `MODE #{new} +o {user}` |
| **User switches channel** | Broadcast all: `>>>> User '{USER}' moved to channel '({no}) {name}' >>>>\r\n` | Old channel IRC users: `:{mask} PART #{old}`. New channel IRC users: `:{mask} JOIN #{new}` (plus `353`/`366` if mover is IRC) |
| **Channel OP changes / promoted** | Target: `--- You are the channel operator now! ---\r\n` | All IRC users in channel: `:nccchat.local MODE #{ch} -o {oldOp}` (if applicable) and `:nccchat.local MODE #{ch} +o {newOp}` |
| **Channel password set / removed** | OP notice (`--- Password set ... ---` / `--- Channel protection removed ---`) | All IRC users in channel: `:{opMask} MODE #{ch} +k *` (never broadcast plaintext key to non-OPs!) or `:{opMask} MODE #{ch} -k *` |
| **User dropped to Lobby (`.dc` / `KICK`)** | Broadcast all + target notice | Old channel IRC users: `:{opMask} KICK #{old} {target} :Dropped to Lobby`. If `target` is IRC: auto-`JOIN #Lobby` + `353`/`366`. `#Lobby` IRC users: `:{targetMask} JOIN #Lobby` |
| **Channel invite (`.in` / `INVITE`)** | Target interrupt message (incl. password if set) | If `target` is IRC: `:{opMask} INVITE {target} #{ch}` + `:NickServ!service@nccchat NOTICE {target} :Channel key is '<pw>'` (if protected) |
| **Admin drops user (`.du` / `KILL`)** | Broadcast all: `--- {target} --- (dropped by {admin})\r\n` | Target (if IRC): `ERROR :Killed by {admin}`. Peers: `:{targetMask} QUIT :Dropped by {admin}` |
| **Admin promoted (`.ad` / first `.re`)** | Broadcast all: `({slot}) {user} >>> ADMIN\r\n` | `:ChatServ!service@nccchat NOTICE * :({slot}) {user} is now an Admin` |

---

## 6. Virtual Services (`NickServ` & `ChatServ`)

To expose `nccchat`-specific account and admin actions cleanly inside standard IRC clients:

- **`/msg NickServ REGISTER <password>`** → executes same logic as `.re <password>` (min 3 chars; first registered user becomes Admin).
- **`/msg NickServ IDENTIFY <password>`** → executes same logic as `.li <password>`.
- **`/msg NickServ STATUS`** → reports current role (`GUEST`/`USER`/`ADMIN`), slot number, and channel.
- **`/msg NickServ HELP`** → lists available `NickServ` commands.
- **`/msg ChatServ USERS`** → sends formatted list of all online users, slots, channels, and flags (equivalent to `.s`).
- **`/msg ChatServ ADMIN <username>`** *(Admin only)* → grants Admin role (equivalent to `.ad`).
- **`/msg ChatServ DROP <nick|slot>`** *(Admin only)* → disconnects user (equivalent to `.du`).
- **`/msg ChatServ HELP`** → lists `ChatServ` commands.

All service responses are sent as `:<Service>!service@nccchat NOTICE <nick> :<text>` so AdiIRC displays them cleanly without popping up unwanted query windows (or displays them right in the active query if opened).
