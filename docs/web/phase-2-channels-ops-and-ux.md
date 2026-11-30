# Phase 2: Channels, OP/Admin Controls & Full Retro-Modern UX

## Objective

Bring the Web frontend to **100% functional parity** with Telnet, SSH, and IRC: interactive custom channel creation and switching (including password-protected channels and one-click invites), Channel OP controls, Admin actions, Guest nickname changes, customizable speech/whisper verbs, classic `<slot>[TAB]` / `<nick>[TAB]` completion, slash & dot command shortcuts, and polish (themes + opt-in notifications).

---

## Scope of Phase 2

### Backend (`WebClient.cs` & `WebProtocol.cs`)
1. **Channel Lifecycle:**
   - `channel_create` (`name`): requires `Role != UserRole.Guest`. Calls `Server.TryCreateChannel` + `Server.BroadcastChannelCreated` (which updates channel lists on all connected Web clients and emits `PART` + `JOIN` / `NOTICE` to IRC and classic announcements to Telnet/SSH).
   - `channel_join` (`channelNumber` or `channelName`, optional `password`):
     - Resolves by channel number first (matching `.c <no>`), or by name via `Server.TryFindChannelByName` (matching `/join #Name`).
     - Calls `Server.TrySwitchChannel` + `Server.BroadcastUserSwitchedChannel` + `Server.NotifyPromotedOp(promotedOp)`.
     - Returns structured error on wrong password (`wrong_channel_password`), guest restriction (`registration_required`), or unknown channel (`channel_not_found`).
   - `channel_leave`: switches back to channel `0` (`Lobby`) cleanly.
2. **Channel OP Controls (requires `Prefs.IsChannelOP()` in a non-Lobby channel):**
   - `channel_password`: set password (`>= 1` char, max `30`) or clear password (`null`/empty) via `Server.TrySetChannelPassword` + `Server.BroadcastChannelPasswordChanged`.
   - `channel_invite`: target by `targetSlot`; validates target is active and not already in the channel; invokes `target.OnChannelInvite(this, chNo, chName, chPassword)` + sends confirmation notice to inviter.
   - `channel_kick`: target by `targetSlot`; calls `Server.TryDropUserFromChannel` + `Server.BroadcastUserDroppedFromChannel`.
   - `channel_op`: target by `targetSlot`; calls `Server.TryChangeChannelOp` + `Server.BroadcastChannelOpChanged`.
3. **Admin Controls (requires `Role == UserRole.Admin`):**
   - `admin_drop`: target by `targetSlot`; prevents self-drop; calls `AccountService.TryDropUser`.
   - `admin_grant`: target by `username`; calls `AccountService.TryGrantAdmin`.
4. **Guest Rename & User Preferences:**
   - `nick`: allowed while `Role == UserRole.Guest`; validates nick rules; calls `Server.TryRenameClient` + `Server.BroadcastUserRenamed`.
   - `prefs`: updates `sayVerb` (`.ns`, 1–20 printable chars) and/or `whisperVerb` (`.nw`, 1–20 printable chars), persisting in `this.Prefs` for the session so Telnet, SSH, IRC, and Web users all see the custom verb immediately.
5. **State Sync (`refresh_state`):**
   - Returns fresh `state_snapshot` (`self`, `channels`, `users`) in case the client wants to reconcile after an invite or UI navigation.

---

## Frontend UX Design (`wwwroot/`)

### 1. Three-Pane Responsive Layout

- **Desktop (`>= 960px`):**
  - **Left Sidebar (`220px`):** Active channels list (`#0 Lobby`, `#1 RetroRoom 🔒`, ...) with live user counts and active indicator; `+ Create Channel` button (disabled with tooltip for Guests, enabled immediately once registered/logged in); quick `Account / Settings` footer button.
  - **Center Pane (flex):** Channel header bar (channel name, lock badge, OP gear button if current user is Channel OP, current user role badge), live timeline, and composer bar.
  - **Right Sidebar (`220px`):** Online users grouped into **In this channel** (at top, showing `@` OP badge) and **Other channels** (showing `#ChannelName` pill), each showing `(slot)` + `nick` + `[A]`/`[U]`/`[G]` badge.
- **Tablet & Mobile (`< 960px`):**
  - Center pane fills `100%` width.
  - Header buttons toggle slide-over **Channels** (left) and **Users** (right) drawers with backdrop click-to-close.

### 2. Channel Interactions & Modals
- **Switch channel:** Clicking any channel in the sidebar sends `channel_join`. If the channel has `hasPassword: true`, a compact password dialog prompts for the key first (and re-prompts cleanly on `wrong_channel_password`).
- **Create channel:** Clicking `+ Create Channel` opens a dialog for room name (3–30 chars) and immediately enters the new room as Channel OP.
- **One-click Invite Banner:** When `channel_invite` arrives, display both an inline timeline card and a dismissible banner:
  - *"Alice invited you to #RetroRoom"* + **[Join Room]** button (automatically passes the invited password if included!) + **[Dismiss]**.
- **Channel OP Toolbar (visible when `self.isChannelOp && self.channelNumber > 0`):**
  - Button to **Set / Change / Remove Channel Password**.
  - Clicking any user in the right sidebar opens a lightweight action popover:
    - **Whisper** (always available for other users)
    - **Invite to current channel** (when OP & target is in another room)
    - **Kick to Lobby** (when OP & target is in same room)
    - **Transfer OP** (when OP & target is in same room)
    - **Drop from Chat** (when Admin)
    - **Grant Admin** (when Admin & target is Registered non-Admin)

### 3. Retro BBS Input Ergonomics
- **Classic & IRC Command Parser:** Full support for every command listed in [protocol-and-api.md Section 6](protocol-and-api.md#6-frontend-input-command-shortcuts-parsed-client-side--json-messages) (`!<slot>`, `/msg`, `/me`, `.re`, `.li`, `.cr`, `.c`, `/join`, `/part`, `.p`, `.un`, `.in`, `.dc`, `.cm`, `.ad`, `.du`, `/nick`, `.ns`, `.nw`, `.t`, `.s`, `.h`, `.x`).
- **Tab Completion:**
  - Typing `<slot>[TAB]` (e.g. `3` + `Tab`) replaces with `<username>: ` — faithfully recreating the original NCC BBS shortcut!
  - Typing a partial nickname prefix + `Tab` cycles matching online usernames (adding `: ` at start of line, or plain nick mid-line).
- **Input History:** `ArrowUp` / `ArrowDown` cycles the last 50 sent messages/commands (skipping `.li` / `.re` / `.p` / `/login` / `/register` lines so passwords are never recalled in plaintext!).

### 4. Appearance, Timestamps & Notifications (`localStorage`)
- **Dark / Light mode toggle** (implemented in Phase 1, persisted in `localStorage`) — ensure all new Phase 2 modals, popovers, invite banners, and channel sidebar states maintain accessible WCAG AA contrast in both Dark and Light themes.
- **Timestamps toggle** (`.t` or settings switch, saved in `localStorage`).
- **Notifications (opt-in, off by default):**
  - Unread message counter in browser tab title (`(3) nccchat — #Lobby`) when tab is hidden (`document.hidden`).
  - Optional subtle Web Audio API retro beep on incoming whispers or mentions (`nick`), strictly opt-in via Settings toggle.
- **Account & Preferences Modal (strict American English `en-US`):**
  - Guests can register (`.re`) or log in (`.li`) mid-session without disconnecting, or rename themselves (`/nick`).
  - All users can customize speech verb (`.ns`) and whisper verb (`.nw`).

---

## Phase 2 Verification Plan

1. **Channel Lifecycle Cross-Transport Sync:**
   - Web user registers (`.re` / modal) → creates `#WebRoom` → Telnet `.s` and IRC `LIST` immediately display `#WebRoom`.
   - Web OP sets password → lock icon appears on other Web clients, IRC sees `MODE #WebRoom +k *`.
   - Unauthorized user joining `#WebRoom` without password receives `wrong_channel_password`; joining with password succeeds.
   - Web OP invites a Telnet user and another Web user → invited Web user receives `channel_invite` with password and joins via one-click button.
   - Web OP kicks a user → kicked user returns to `#Lobby` across Web, Telnet, and IRC.
   - Web OP transfers OP (or disconnects) → next user promoted, OP badge and toolbar transfer cleanly.
2. **Admin & Guest Actions:**
   - Admin drops an online user from Web → user disconnects (`4007` on Web, `QUIT` on IRC, drop notice on Telnet).
   - Admin promotes a registered user → `role` updates live to `Admin` and Admin menu unlocks immediately.
   - Guest renames via `/nick` → updates live across Web user list, IRC `NICK`, and Telnet notice; blocked once registered.
3. **UX & Security Checks:**
   - Password commands (`.li`, `.re`, `.p`) are excluded from `ArrowUp` input history.
   - `<slot>[TAB]` and `<nick>[TAB]` completion work without losing focus.
   - Mobile viewport (`375×812`) drawers open/close smoothly and composer stays above virtual keyboard.
