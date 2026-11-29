# Phase 1: Core Session & Event Abstraction

## Objective

Decouple `Server` and `ChatCommands` from the concrete `TelnetClient` class and raw terminal string broadcasting by introducing an `IChatClient` interface and structured event notifications.

**Invariant:** At the end of Phase 1, **Telnet and SSH behavior must be 100% identical** (byte-for-byte identical output, identical locking guarantees, zero regressions). No IRC networking code is added in this phase.

---

## Why Phase 1 Must Come First

Currently:
- [Server.cs](../../Server.cs) stores `Dictionary<int, TelnetClient> telnets` and broadcasts pre-formatted strings (`Server.SendAll(...)`, `Server.sendToChannel(...)`) straight to `TelnetClient.SendInterruptMessage(...)` and `TelnetClient.SendInterruptWhisper(...)`.
- [ChatCommands.cs](../../ChatCommands.cs) directly constructs terminal strings for channel creation, channel switching, kicks, invites, OP promotion, admin upgrades, and quits.
- An IRC client cannot parse those terminal strings back into structured `JOIN`/`PART`/`PRIVMSG`/`MODE`/`KICK` frames reliably.

Extracting the session contract first keeps the IRC implementation clean and prevents duplicating business logic (slots, IP deduplication, channel OP transfer, password checks, account roles).

---

## Detailed Design

### 1. New File: `IChatClient.cs`

Define a shared session interface implemented by `TelnetClient` (Phase 1) and `IrcClient` (Phase 2):

```csharp
namespace chat
{
	public enum ChatClientState
	{
		Connecting,
		Authenticating, // TelnetClient: SENDGREETING / USERNAME; IrcClient: pre-registration
		Active          // In chat (equivalent to TelnetClient.ClientStates.TEXT)
	}

	public enum UserRole
	{
		Guest,
		User,
		Admin
	}

	public interface IChatClient
	{
		int SlotNumber { get; }
		string Username { get; set; }
		string FormattedUser { get; }
		ChatClientState State { get; set; }
		UserRole Role { get; set; }
		UserPrefs Prefs { get; }
		bool IsActive { get; }

		bool HasIp(string ip);
		void Disconnect(string reason = null);

		// Structured event callbacks (never called while holding Server.telnetsLock!)
		void OnChannelMessage(IChatClient sender, int channelNumber, string channelName, string verb, string message, bool isAction = false);
		void OnWhisperReceived(IChatClient sender, string verb, string message);
		void OnUserJoinedChat(IChatClient joinedUser);
		void OnUserLeftChat(IChatClient leftUser, string reason, bool isNormalExit);
		void OnUserDroppedByAdmin(IChatClient droppedUser, IChatClient admin);
		void OnChannelCreated(IChatClient creator, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName);
		void OnUserSwitchedChannel(IChatClient user, int oldChannelNumber, string oldChannelName, int newChannelNumber, string newChannelName);
		void OnUserDroppedFromChannel(IChatClient operatorUser, IChatClient droppedUser, int oldChannelNumber, string oldChannelName);
		void OnChannelOpChanged(IChatClient previousOp, IChatClient newOp, int channelNumber, string channelName, string channelPassword, bool previousOpLeft);
		void OnChannelPasswordChanged(IChatClient operatorUser, int channelNumber, string channelName, bool isProtected);
		void OnChannelInvite(IChatClient inviter, int channelNumber, string channelName, string channelPassword);
		void OnUserPromotedToAdmin(IChatClient promotedUser);
		void OnSystemNotice(string message);
	}
}
```

> **Note on existing enums:** Either keep `TelnetClient.ClientStates` / `TelnetClient.UserStates` mapped to `ChatClientState` / `UserRole` or replace them cleanly across the 3 files that reference them (`TelnetClient.cs`, `Server.cs`, `ChatCommands.cs`).

### 2. Refactor `Server.cs`

1. **Registry generalization:**
   - Change `Dictionary<int, TelnetClient> telnets` → `Dictionary<int, IChatClient> clients` (keep `telnetsLock` or rename to `clientsLock`).
   - Update `TryRegisterClient<TClient>(string ip, Func<int, TClient> clientFactory, out TClient createdClient, ...)` (generic with `where TClient : class, IChatClient`) so both `TelnetClient` and `IrcClient` register atomically with the same 1-connection-per-IP and slot `1`–`999` guarantees.
   - Add lookup helper `GetClientByName(string username)` (case-insensitive, active clients only) alongside `GetClientById(int slotNumber)` — required by IRC `PRIVMSG <nick>`, `WHOIS`, `KICK`, `INVITE`, `MODE +o`, `KILL`.
   - Add channel lookup helpers:
     - `TryFindChannelByName(string channelName, out int channelNumber, out string canonicalName)` (case-insensitive; `"Lobby"` → `0`).
     - `GetActiveChannelsSnapshot()` returning `(int Number, string Name, int UserCount, bool HasPassword)` for IRC `LIST`.
     - `GetChannelMembersSnapshot(int channelNumber)` for IRC `NAMES` / `WHO`.
2. **Channel transition outputs:**
   - Update `TryCreateChannel`, `TrySwitchChannel`, `TryDropUserFromChannel`, and `TryChangeChannelOp` to also report `out int oldChannelNumber, out string oldChannelName` (captured atomically under the lock before mutating `UserPrefs`), so IRC notifications know exactly which `#oldChannel` to send `PART`/`KICK` for!
   - Update `TryClaimUsername` to reserve virtual IRC service names (`NickServ`, `ChatServ`) or allow configuring reserved names so terminal users cannot shadow `NickServ`.
3. **Structured broadcast helpers on `Server`:**
   - `BroadcastChannelMessage(IChatClient sender, int channelNumber, string channelName, string verb, string message, bool isAction = false)`
   - `SendWhisper(IChatClient sender, IChatClient target, string verb, string message)`
   - `BroadcastUserJoinedChat(IChatClient user)`
   - `BroadcastUserLeftChat(IChatClient user, string reason, bool isNormalExit)`
   - `BroadcastChannelCreated(...)`
   - `BroadcastUserSwitchedChannel(...)`
   - `BroadcastUserDroppedFromChannel(...)`
   - `BroadcastChannelOpChanged(...)`
   - `BroadcastChannelPasswordChanged(...)`
   - `BroadcastUserDroppedByAdmin(...)`
   - `BroadcastUserPromotedToAdmin(...)`
4. **Concurrency rule (critical):**
   - **Never invoke any `IChatClient.On*` callback while holding `clientsLock`!** Always take a snapshot via `GetClientSnapshot()` under lock, release the lock, then iterate and invoke callbacks—preserving `nccchat`'s existing deadlock-free design.
   - Ensure `UserPrefs` mutations inside `TryCreateChannel` / `TrySwitchChannel` / `TryDropUserFromChannel` / `TryChangeChannelOp` / password updates remain synchronized under `clientsLock` so concurrent IRC `LIST`/`NAMES`/`WHO` snapshots never observe torn channel state.

### 3. Refactor `TelnetClient.cs` & `ChatCommands.cs`

- Implement `IChatClient` on `TelnetClient`:
  - Each `On*` callback reproduces the **exact existing BBS text output** via `SendInterruptMessage(...)` / `SendInterruptWhisper(...)` / `SendToUser(...)`.
  - Keep `TelnetClient.Run()`, Telnet IAC negotiation, ANSI escape filtering, `<slot>[TAB]` completion, and `IClientTransport` (`TelnetTransport` + `SshTransport`) completely unchanged.
- Update [ChatCommands.cs](../../ChatCommands.cs) so `.cr`, `.c`, `.p`, `.un`, `.in`, `.dc`, `.cm`, `.ad`, `.du`, `.x`, `.li`, `.re` invoke the new `Server.Broadcast*` helpers instead of formatting global strings directly.
- Update `MessageItem` in [Server.cs](../../Server.cs) to reference `IChatClient` (or keep `TelnetClient` for terminal dot-commands while `IrcClient` dispatches directly to shared `Server` + `UserDB` operations via the same serialized queue or thread-safe `Server` methods).
  - **Recommended:** Route IRC chat actions (messages, channel create/switch/kick/op/drop) through `Server`'s `BlockingCollection` worker queue (or keep `Server` mutations strictly serialized) so ordering between Telnet, SSH, and IRC events is deterministic.

---

## Files Touched in Phase 1

| File | Action |
| --- | --- |
| `IChatClient.cs` | **Create** — `IChatClient`, `ChatClientState`, `UserRole` |
| `Server.cs` | **Modify** — generalize registry to `IChatClient`, add channel lookup/snapshot helpers & structured `Broadcast*` methods |
| `TelnetClient.cs` | **Modify** — implement `IChatClient` callbacks preserving exact terminal formatting |
| `ChatCommands.cs` | **Modify** — call `Server.Broadcast*` helpers & use `IChatClient` where appropriate |
| `Main.cs` | **Modify** — update `new Dictionary<int, IChatClient>()` passed to `Server` |

---

## Acceptance Criteria & Verification

- [ ] `dotnet build` compiles with 0 warnings and 0 errors.
- [ ] All existing Telnet features work identically:
  - Greeting/username prompt, chat messages, `!<slot>` whispers with ANSI highlight, `<slot>[TAB]` completion.
  - `.re`, `.li`, `.cr`, `.c`, `.p`, `.un`, `.in`, `.dc`, `.cm`, `.s`, `.ad`, `.du`, `.x`.
  - Channel OP automatic transfer on disconnect or channel leave.
  - One-connection-per-IP rejection.
- [ ] All existing SSH tests pass (welcome banner, idle timeout, keepalives, graceful Ctrl+C / `.x` exit, hangup broadcast).
- [ ] No socket I/O occurs under `clientsLock` (verified by code review).
