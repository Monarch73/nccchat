# Phase 3: Channels, Authentication (`NickServ`), Ops, Modes, Kick & Invite

## Objective

Bring IRC users to full feature parity with Telnet and SSH users:
- Register and authenticate accounts via `PASS` on connect or `/msg NickServ IDENTIFY|REGISTER <password>`.
- Join existing channels or create new channels via `/join #ChannelName [password]`, enforcing `nccchat`'s single-channel model cleanly.
- Manage channel passwords (`MODE +k` / `-k`), channel operators (`MODE +o`), invitations (`INVITE`), kicks back to `#Lobby` (`KICK`), and admin actions (`KILL`, `ChatServ`).
- Keep AdiIRC channel windows, nicklist `@` prefixes, and channel lists live-synced when Telnet/SSH users run `.cr`, `.c`, `.p`, `.un`, `.in`, `.dc`, `.cm`, `.ad`, or `.du`.

---

## Detailed Design

### 1. Account Authentication (`PASS` + `NickServ` / `ChatServ`)

Create a shared helper (e.g., `AccountService.cs` or shared methods on `Server` / `UserDB`) so [ChatCommands.cs](../../ChatCommands.cs) (`.li`, `.re`, `.ad`) and `IrcClient` (`PASS`, `NickServ`, `ChatServ`) execute the **exact same** validation, PBKDF2 verification, and first-user-becomes-Admin logic without duplication.

#### Pre-Registration `PASS <password>`
- Stored on `IrcClient` during handshake (cleared from memory immediately after login attempt).
- Upon registration completion (right after `Server.TryClaimUsername` succeeds):
  - Look up `UserDB.FindByName(nick.ToLowerInvariant())`.
  - If account exists and `VerifyPassword` succeeds:
    - Upgrade `Role` to `Admin` (if `dbuser.admin || dbuser.id == 1`) or `User`.
    - Send `:NickServ!service@nccchat NOTICE <nick> :Password accepted — logged in as <Role>.`
    - If `Admin`, broadcast `Server.BroadcastUserPromotedToAdmin(this)`.
  - If password fails or account doesn't exist:
    - Send `:NickServ!service@nccchat NOTICE <nick> :Login failed (wrong password or unregistered nick). Connected as GUEST; use /msg NickServ REGISTER <pw> or IDENTIFY <pw>.`
    - *(Design choice: keeping the user connected as `GUEST` with a clear notice is friendlier for clients with saved server passwords, while still preventing guest access to restricted channel commands.)*

#### Virtual `NickServ` & `ChatServ` Routing (`PRIVMSG`)
When `IrcClient` receives `PRIVMSG NickServ :<args>` or `PRIVMSG ChatServ :<args>`:
- **`NickServ REGISTER <password>`**:
  - Same rules as `.re`: must be `Guest`, password >= 3 chars, nick not already in `UserDB`.
  - First registered account (`id == 1`) automatically becomes `Admin` and broadcasts promotion.
- **`NickServ IDENTIFY <password>`**:
  - Same rules as `.li`: verifies PBKDF2 password against current nick, upgrades `Role` to `User` or `Admin`.
- **`NickServ STATUS`**:
  - Replies with nick, slot number, role (`Guest`/`User`/`Admin`), and current channel (`(#<no>) <name>`).
- **`NickServ HELP`**:
  - Sends command summary via `NOTICE`.
- **`ChatServ USERS`**:
  - Sends formatted snapshot of online users (slot, nick, channel, role/OP/protected flags — equivalent to `.s`).
- **`ChatServ ADMIN <username>`** *(Admin only)*:
  - Equivalent to `.ad <username>` (updates DB + upgrades online user + broadcasts promotion).
- **`ChatServ DROP <nick|slot>`** *(Admin only)*:
  - Equivalent to `.du <slot>` (disconnects target user + broadcasts drop + transfers OP if needed).

---

### 2. Full Channel Lifecycle (`JOIN` & `PART`)

#### `JOIN #Channel [key]`
1. Validate channel name starts with `#`, length 2..31, no invalid IRC chars (`403 ERR_NOSUCHCHANNEL` / `476 ERR_BADCHANMASK`).
2. Strip `#` → `requestedName`.
3. **If `requestedName` is `"Lobby"` (case-insensitive):**
   - Already in channel `0`? No-op (or reply `353`/`366` if user had `PART`ed).
   - Otherwise call `Server.TrySwitchChannel(this, 0, "", ...)` (allowed even for `Guest` if somehow outside Lobby, and for `User`/`Admin`):
     - Automatically emits `PART #<oldChan>` and `JOIN #Lobby` + `332` + `353` + `366`.
     - Broadcasts `Server.BroadcastUserSwitchedChannel(...)` + `Server.NotifyPromotedOp(...)`.
4. **If `requestedName` is a custom channel:**
   - Must be `User` or `Admin` (matching `.c`/`.cr`). If `Guest`:
     - Reply `:nccchat.local 481 <nick> :Please login or register first (/msg NickServ IDENTIFY <pw> or REGISTER <pw>).`
     - Return without changing channel.
   - Check `Server.TryFindChannelByName(requestedName, out int targetNo, out string canonicalName)`:
     - **Channel exists:**
       - Already on `targetNo`? Return (idempotent).
       - Call `Server.TrySwitchChannel(this, targetNo, suppliedKey, ...)`:
         - Wrong/missing password → reply `:nccchat.local 475 <nick> #<canonicalName> :Cannot join channel (+k) - bad key`.
         - Success → emit `:{selfMask} PART #<oldName>`, `:{selfMask} JOIN #<canonicalName>`, `332` topic, `353` names (with `@` for Channel OP), `366` end of names; broadcast `Server.BroadcastUserSwitchedChannel(...)` + OP transfer if leaving user was OP of old channel.
     - **Channel does NOT exist:**
       - Call `Server.TryCreateChannel(this, requestedName, ...)`:
         - No free channel slot (`1..255` full) → reply `:nccchat.local 471 <nick> #<requestedName> :No free channel slots available`.
         - Success → emit `:{selfMask} PART #<oldName>`, `:{selfMask} JOIN #<requestedName>`, `332`, `353` (`@<nick>`), `366`, and `:nccchat.local MODE #<requestedName> +o <nick>`; broadcast `Server.BroadcastChannelCreated(...)` + OP transfer for old channel.

> **AdiIRC UX Note:** Because `nccchat` is single-channel, sending `:{selfMask} PART #<oldName>` immediately before `:{selfMask} JOIN #<newName>` cleanly closes or marks parted the old channel window in AdiIRC while opening the new channel tab with an accurate nicklist.

#### `PART #Channel [:reason]`
- If user is not on `#Channel`: reply `442 <nick> #Channel :You're not on that channel`.
- If `#Channel` is a custom channel (`channelNumber != 0`):
  - Switch user back to `Lobby` (`Server.TrySwitchChannel(this, 0, "", ...)`)!
  - Emit `:{selfMask} PART #<oldChan> :<reason>` followed by `:{selfMask} JOIN #Lobby` + `332` + `353` + `366`.
  - Broadcast channel switch and any OP transfer on the departed channel.
- If `#Channel` is `#Lobby`:
  - Send `:{selfMask} PART #Lobby` and mark client detached from `#Lobby` (or keep user in Lobby with a `NOTICE` explaining Lobby is the default room — detaching until next `JOIN #Lobby` or `QUIT` matches AdiIRC closing a channel tab cleanly).

---

### 3. Channel Modes, Ops, Kicks, Invites & Admin Kills

#### `MODE #Channel [modes [args...]]`
- **Query (`MODE #Channel` with no mode string):**
  - Look up channel; reply `324 <nick> #<chan> +k` if password-protected (never reveal the key in `324`!) or `324 <nick> #<chan> +`.
- **Set modes (requires `Prefs.IsChannelOP()` on that channel; otherwise `482 ERR_CHANOPRIVSNEEDED`):**
  - `+k <password>` → equivalent to `.p <password>`:
    - Calls `Server.TrySetChannelPassword(this, password)` (under `clientsLock`), sends confirmation `NOTICE`, broadcasts `Server.BroadcastChannelPasswordChanged(..., isProtected: true)` → IRC channel members see `:{opMask} MODE #<chan> +k *`.
  - `-k` (with optional dummy arg) → equivalent to `.un`:
    - Calls `Server.TrySetChannelPassword(this, "")`, broadcasts `Server.BroadcastChannelPasswordChanged(..., isProtected: false)` → IRC channel members see `:{opMask} MODE #<chan> -k *`.
  - `+o <targetNick>` → equivalent to `.cm <slot>`:
    - Looks up `target` via `Server.GetClientByName(targetNick)` (`441 ERR_USERNOTINCHANNEL` if missing or in different channel).
    - Calls `Server.TryChangeChannelOp(this, target.SlotNumber, ...)` (remember: in `nccchat` a channel has **one** OP, so transferring OP demotes the requester and promotes the target!).
    - Broadcasts `Server.BroadcastChannelOpChanged(...)` → all IRC members in the channel receive `:nccchat.local MODE #<chan> -o <oldOp>` and `:nccchat.local MODE #<chan> +o <newOp>`, keeping AdiIRC's `@` prefix in sync!
  - Unsupported mode flag → reply `472 <nick> <char> :is unknown mode char to me`.

#### `KICK #Channel <targetNick> [:reason]`
- Maps to `.dc <slot>` (Channel OP drops user back to `Lobby`):
  - Requires `Prefs.IsChannelOP()` (`482 ERR_CHANOPRIVSNEEDED` otherwise).
  - Resolve `target` by nick (`441` if not in channel).
  - Call `Server.TryDropUserFromChannel(this, target.SlotNumber, ...)`.
  - Broadcast `Server.BroadcastUserDroppedFromChannel(...)`:
    - IRC members in `#<oldChan>` (including target if IRC) receive `:{opMask} KICK #<oldChan> <targetNick> :<reason or "Dropped to Lobby">`.
    - Target (if IRC) automatically receives `:{targetMask} JOIN #Lobby` + `353`/`366`.
    - `#Lobby` IRC members receive `:{targetMask} JOIN #Lobby`.
    - Telnet/SSH users receive the classic `--- User (...) dropped down to channel LOBBY ---` message.

#### `INVITE <targetNick> #Channel`
- Maps to `.in <slot>`:
  - Requires `Prefs.IsChannelOP()` (`482` otherwise).
  - Resolve `target` by nick (`401 ERR_NOSUCHNICK` if offline; `443 ERR_USERONCHANNEL` if already in channel).
  - Reply `341 <nick> <targetNick> #<chan>` to inviter.
  - Call `target.OnChannelInvite(this, channelNo, channelName, channelPassword)`:
    - If `target` is Telnet/SSH → sends classic interrupt invite message (including password if set).
    - If `target` is IRC → sends `:{opMask} INVITE <targetNick> #<chan>`, plus `:NickServ!service@nccchat NOTICE <targetNick> :Channel #<chan> is password-protected; use /join #<chan> <password>` if protected.

#### `KILL <targetNick> [:reason]`
- Maps to `.du <slot>` (Admin only):
  - If `Role != UserRole.Admin` → reply `481 ERR_NOPRIVILEGES`.
  - Look up `target` (`401` if not found).
  - Call `Server.RemoveMe(target, out promotedOp)`, notify `target`, disconnect `target`, broadcast `Server.BroadcastUserDroppedByAdmin(target, this)`, and `Server.NotifyPromotedOp(promotedOp)`.

---

### 4. Synchronized Cross-Transport Callbacks on `IrcClient`

Complete all remaining `IChatClient.On*` callbacks on `IrcClient`:
- `OnChannelCreated`: if another user leaves `this`'s current channel to create a new room → emit `:{creatorMask} PART #{oldChan}`.
- `OnUserSwitchedChannel`:
  - If `oldChan == this.CurrentChannel` → emit `:{userMask} PART #{oldChan}`.
  - If `newChan == this.CurrentChannel` → emit `:{userMask} JOIN #{newChan}`.
- `OnUserDroppedFromChannel`:
  - If `oldChan == this.CurrentChannel` → emit `:{opMask} KICK #{oldChan} {droppedNick} :Dropped to Lobby`.
  - If `ReferenceEquals(droppedUser, this)` → also emit `:{selfMask} JOIN #Lobby` + `353`/`366`.
  - Else if `this.CurrentChannel == 0` → emit `:{droppedMask} JOIN #Lobby`.
- `OnChannelOpChanged`:
  - If `channelNumber == this.CurrentChannel` → emit `MODE #{chan} -o {prev}` (if any) and `MODE #{chan} +o {newOp}`.
  - If `ReferenceEquals(newOp, this)` and channel has a password → send `NickServ` `NOTICE` with the channel password (matching `.cm` / OP promotion behavior).
- `OnChannelPasswordChanged`:
  - If `channelNumber == this.CurrentChannel` → emit `:{opMask} MODE #{chan} +k *` or `-k *`.
- `OnChannelInvite`: emit `:{inviterMask} INVITE {self} #{chan}` (+ `NOTICE` with key if protected).
- `OnUserDroppedByAdmin`:
  - If `ReferenceEquals(droppedUser, this)` → send `ERROR :Closing Link: Dropped by {admin}`.
  - Else → emit `:{droppedMask} QUIT :Dropped by {admin}`.
- `OnUserPromotedToAdmin`: send `:ChatServ!service@nccchat NOTICE {self} :({slot}) {user} is now an Admin`.

---

## Files Touched in Phase 3

| File | Action |
| --- | --- |
| `AccountService.cs` | **Create** — shared register/login/admin helpers wrapping `UserDB` and `Server` |
| `Server.cs` | **Modify** — add thread-safe `TrySetChannelPassword`, ensure all channel state changes emit structured events |
| `ChatCommands.cs` | **Modify** — delegate `.re`, `.li`, `.ad`, `.p`, `.un` through shared helpers so IRC & terminal stay 100% consistent |
| `IrcClient.cs` | **Modify** — implement `PASS`, `NickServ`, `ChatServ`, full `JOIN`/`PART`, `MODE`, `KICK`, `INVITE`, `KILL`, and all `On*` sync callbacks |

---

## Acceptance Criteria & Test Plan

- [ ] **Account auth:**
  - First user registering via `/msg NickServ REGISTER secret` becomes `Admin` in `chat.db`; subsequent users become `User`.
  - Reconnecting with `PASS secret` authenticates automatically on connect.
  - Wrong password stays `Guest` and receives clear `NickServ` `NOTICE`.
- [ ] **Channel creation & switching:**
  - Guest attempting `JOIN #Secret` receives `481` error.
  - Registered IRC user running `JOIN #Retro` creates channel `1` (`Retro`), receives `PART #Lobby`, `JOIN #Retro`, `353` (`@nick`), `366`, and `MODE #Retro +o nick`.
  - Telnet user running `.c 1` triggers `:telnetUser!slot2@nccchat JOIN #Retro` in AdiIRC's nicklist.
  - IRC user running `JOIN #Lobby` switches back cleanly and triggers OP transfer (`MODE #Retro +o telnetUser`) if they were OP.
- [ ] **Passwords & invites:**
  - `MODE #Retro +k pass123` protects channel; `JOIN #Retro` without key fails with `475`; `JOIN #Retro pass123` succeeds.
  - `MODE #Retro -k` removes protection.
  - Telnet `.in <ircSlot>` delivers `INVITE` + password notice to AdiIRC; IRC `INVITE <telnetNick> #Retro` delivers classic invite message to Telnet.
- [ ] **Kicks, OP transfer & Admin drop:**
  - `KICK #Retro <telnetNick>` drops Telnet user to Lobby; Telnet `.dc <ircSlot>` kicks IRC user out of `#Retro` and auto-joins `#Lobby`.
  - `MODE #Retro +o <user>` transfers OP status cleanly (`-o` old OP, `+o` new OP).
  - Admin `KILL <nick>` / `/msg ChatServ DROP <nick>` disconnects target cleanly and frees their IP/slot.
