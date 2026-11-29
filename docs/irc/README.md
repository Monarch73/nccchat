# IRC Transport Specification for `nccchat`

This directory contains the architecture, protocol mapping, and phased implementation plan for adding an **IRC server transport** (RFC 1459 / RFC 2812, tested against standard desktop IRC clients such as **AdiIRC**, mIRC, HexChat, Irssi, and WeeChat) alongside the existing **Telnet** and **SSH** transports.

## Goals

- Allow users to connect with a standard IRC client (e.g., AdiIRC on port `6667`) and chat seamlessly with Telnet and SSH users in the same rooms, whispers, user list, and SQLite account database (`chat.db`).
- Keep **zero external NuGet dependencies** for IRC (plain TCP + optional `SslStream` TLS in .NET 10).
- Preserve 100% backward compatibility with existing Telnet and SSH formatting, retro BBS mechanics, slot numbers (`1`–`999`), one-connection-per-IP enforcement, and deadlock-free concurrency.
- Deliver the feature incrementally across self-contained, testable phases.

## High-Level Architecture

Unlike SSH—which shares [TelnetClient.cs](../../TelnetClient.cs) through the character-stream [IClientTransport.cs](../../IClientTransport.cs) interface—IRC is a structured, message-oriented protocol. Instead of receiving pre-rendered ANSI/terminal text and `\x08 \x08` line-redraw sequences, IRC clients require structured protocol frames (`PRIVMSG`, `JOIN`, `PART`, `QUIT`, `MODE`, `KICK`, `353 RPL_NAMREPLY`, etc.).

```mermaid
flowchart TB
    subgraph Listeners["Network Listeners (Main.cs)"]
        TelnetL["TcpListener :9000\n(TelnetTransport)"]
        SshL["SshChatServer :2222\n(SshTransport)"]
        IrcL["IrcChatServer :6667\n(TCP / optional TLS)"]
    end

    subgraph Sessions["Client Sessions (IChatClient)"]
        TC["TelnetClient\n(Terminal / ANSI formatter\n& line-buffer editor)"]
        IC["IrcClient\n(RFC 1459/2812 frame parser\n& IRC event formatter)"]
    end

    subgraph Core["Shared Chat Core (Server.cs + ChatCommands.cs)"]
        SV["Server\n- Slot registry (1..999)\n- 1-connection-per-IP\n- Channel state (0=Lobby, 1..255)\n- Serialized message queue\n- Structured event dispatcher"]
        DB["UserDB (SQLite)\nPBKDF2 accounts & roles"]
    end

    TelnetL --> TC
    SshL --> TC
    IrcL --> IC
    TC <--> SV
    IC <--> SV
    SV <--> DB
```

## Key Design Decisions

| Decision | Choice | Rationale |
| --- | --- | --- |
| **Channels per user** | **Single active channel** (faithful to `nccchat`) | `UserPrefs` models each user in exactly one channel (`0 = Lobby`, `1..255` custom). When an IRC user runs `/join #Other`, the server emits `:you PART #Old` followed by `:you JOIN #Other`. AdiIRC handles server-initiated `PART` + `JOIN` cleanly without refactoring `nccchat`'s BBS channel model. |
| **Default room on connect** | **Auto-join `#Lobby`** (configurable) | Mirrors Telnet/SSH behavior where connecting places you immediately in `Lobby` (channel `0`). Also accepts explicit `JOIN #Lobby` idempotently. |
| **Guest vs. Registered accounts** | Preserve `nccchat` rules | Guests can chat in `#Lobby` and whisper. Creating/switching channels requires logging in or registering via `PASS <password>` on connect or `/msg NickServ IDENTIFY\|REGISTER <password>`. |
| **Channel name mapping** | `#Lobby` ↔ `Lobby` (case-insensitive) | IRC channels must start with `#` and cannot contain spaces or commas. `nccchat` channel names with spaces map spaces to `_` on the IRC wire (and disallow creating names that collide after normalization). |
| **User slot numbers** | Assigned to IRC clients too (`1`–`999`) | Ensures Telnet/SSH users can see IRC users in `.s`, whisper them via `!<slot> <msg>`, complete them via `<slot>[TAB]`, and target them with `.in`/`.dc`/`.cm`/`.du`. Exposed in IRC hostmask (`nick!slot<N>@nccchat`) and `WHOIS`. |
| **Self-echo suppression** | Per-client formatter | Terminal clients need their own submitted line echoed back (`(1) alice says: hi`). Standard IRC clients display local input immediately and must **not** receive their own `PRIVMSG` echoed back (unless IRCv3 `echo-message` is negotiated in Phase 4). |
| **No-echo / ANSI safety** | Sanitize across transports | Strip ANSI CSI escape sequences going Terminal → IRC, and strip/convert mIRC color/control codes (`\x02`, `\x03`, `\x1D`, `\x1F`, `\x0F`) going IRC → Terminal so neither side gets garbled output. |

## Phased Implementation Roadmap

| Phase | Spec Document | Scope | Deliverable |
| --- | --- | --- | --- |
| **Reference** | [protocol-mapping.md](protocol-mapping.md) | Full RFC 1459/2812 wire format, command/numeric tables, cross-transport event matrix, `NickServ` auth | Complete protocol contract for Phases 2–4 |
| **Phase 1** | [phase-1-core-abstraction.md](phase-1-core-abstraction.md) | Extract `IChatClient` and structured event dispatch from `Server.cs`, `TelnetClient.cs`, `ChatCommands.cs` | Clean core boundary; **zero behavior change** for Telnet & SSH |
| **Phase 2** | [phase-2-irc-mvp.md](phase-2-irc-mvp.md) | `IrcMessage`, `IrcServer`, `IrcClient` MVP: handshake, `#Lobby` chat, whispers, `NAMES`/`LIST`/`WHO`/`WHOIS`/`PING`/`QUIT`, config & Docker | Connect with AdiIRC, chat live with Telnet & SSH users in `#Lobby` |
| **Phase 3** | [phase-3-channels-auth-ops.md](phase-3-channels-auth-ops.md) | Full channel lifecycle (`JOIN`/`PART` custom rooms), `PASS` & `NickServ` auth, `MODE` (`+o`/`+k`/`-k`), `KICK`, `INVITE`, admin `KILL`, live cross-transport sync | Feature parity across IRC, Telnet, and SSH |
| **Phase 4** | [phase-4-hardening-and-tls.md](phase-4-hardening-and-tls.md) | Optional TLS (`6697`), rate/flood limiting, mIRC/ANSI sanitization, optional IRCv3 caps (`echo-message`, `server-time`) | Production hardening & optional modern IRC extras |

## Suggested Execution Order

1. Complete **Phase 1** and run full Telnet + SSH regression tests before writing any IRC networking code.
2. Implement **Phase 2** and validate with both automated TCP/IRC protocol tests and a live **AdiIRC** session alongside Telnet and SSH clients.
3. Implement **Phase 3** to unlock registered channels, passwords, channel ops, kicks, invites, and account registration/login from IRC.
4. Optionally add **Phase 4** if exposing the IRC port beyond localhost/LAN (especially TLS on `6697` and flood protection).
