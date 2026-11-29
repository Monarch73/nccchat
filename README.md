# nccchat — NCC Retro Telnet Chat Server

A retro multiuser Telnet chat server written in C# (.NET 10), faithfully recreating the look, feel, and internal mechanics of a classic early-1990s BBS multiuser chat.

```text
          Conversation - utility
            ******************
            * C * H * A * T *
            ******************
```

---

## History & Background

`nccchat` is modeled after the multiuser chat system of the **NCC (Neusser Computer Club)** mailbox/BBS in Neuss, Germany.

In the late 1980s and early 1990s — before the public Internet became widespread — the **Neusser Computer Club** ran a 24-hour multi-line BBS (featured in German computer magazines such as *Amiga Magazin* in 1991) serving Amiga, MS-DOS, Atari, Apple, and UNIX enthusiasts in the Neuss/Düsseldorf area. Alongside Public Domain/Shareware libraries, personal mailboxes, and UNIX shell accounts, one of its centerpiece features was an interactive multiuser chat.

- **~1991–1993 (Original BBS version):** Written by **Niels Huesken** in **ANSI C** on an **SCO UNIX OpenDesktop** BBS. Rather than using TCP/IP sockets, concurrent dial-in and shell sessions communicated with the chat backend via **UNIX named pipes (FIFOs)**.
- **2011–2012 (Mono C# recreation):** Recreated from memory by **Niels Huesken** in C# using MonoDevelop (and extended by **Markus Feilen**), preserving the original chat's mechanics and classic terminal feel while replacing UNIX named pipes with TCP/Telnet connections and adding SQLite-backed user registration.
- **Modernization (.NET 10 & Docker):** Migrated from Mono / `Mono.Data.Sqlite` to **.NET 10** and `Microsoft.Data.Sqlite`, with salted PBKDF2 password hashing, RFC 854 Telnet IAC handling, deadlock-free concurrency, graceful `SIGTERM`/`SIGINT` shutdown, and Docker / Docker Compose support.

---

## Features & Classic Mechanics

- **Authentic Telnet terminal behavior:** Negotiates binary/server-echo mode so incoming chat lines cleanly backspace over your active input buffer, print the new message, and redraw what you were typing without garbling your prompt.
- **Numbered user slots (`1`–`999`):** Every connected user receives a slot number for quick whispering (`!<no> <msg>`) and `<no>[TAB]` username completion.
- **Channels & Operators:** Registered users can create named channels (`.cr`), protect them with passwords (`.p` / `.un`), invite users (`.in`), drop users back to the Lobby (`.dc`), and pass operator status (`.cm`). If a Channel OP leaves, OP status automatically transfers to another user in the channel.
- **Private whispers & ANSI colors:** Customizable speech/whisper verbs (`.ns` / `.nw`) and 16-color ANSI highlight themes (`.ac` / `.cw` / `.co`).
- **SQLite user accounts & roles:** Guest, User, and Admin roles persisted in `chat.db` with PBKDF2-SHA256 salted password hashes. The very first user to register automatically receives Admin rights.
- **One connection per IP:** Enforces a single active connection per remote IP address to prevent clone flooding.

---

## Quick Start (.NET 10 SDK)

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via `global.json`)

### Build & Run
```bash
# Build
dotnet build

# Run on default port 9000
dotnet run

# Run on a custom port (e.g. 9001)
dotnet run -- 9001
```

### Configuration (Environment Variables)
| Variable | Default | Description |
| --- | --- | --- |
| `CHAT_PORT` | `9000` | TCP listening port (overridden if a port is passed as the first CLI argument) |
| `CHAT_DB_PATH` | `chat.db` | Path to the SQLite database file (parent directories are created automatically) |

---

## Running with Docker

### Docker Compose (Recommended)

By default, [docker-compose.yml](docker-compose.yml) mounts a named Docker volume (`nccchat_data`) at `/data` so your SQLite database (`/data/chat.db`) persists across restarts and image rebuilds:

```bash
# Build and start in the background on port 9000
docker compose up -d --build

# Or expose on a custom host port
CHAT_PORT=9001 docker compose up -d --build

# View logs
docker compose logs -f

# Stop cleanly (handles SIGTERM)
docker compose down
```

#### Database Persistence Options
- **Named Docker volume (default):** Keeps `nccchat_data:/data` in `docker-compose.yml`. Data survives `docker compose down` (use `docker compose down -v` to delete the volume).
- **Host bind mount:** Replace `- nccchat_data:/data` with `- ./data:/data` in `docker-compose.yml` to store `chat.db` directly in a local `./data` directory.
- **Ephemeral (no persistence):** Remove or comment out the `volumes:` section in `docker-compose.yml`.

### Standalone Docker CLI

```bash
# Build image
docker build -t nccchat:latest .

# Run with persistent named volume
docker run -d --name nccchat -p 9000:9000 -v nccchat_data:/data nccchat:latest

# Or run without persistence
docker run -d --name nccchat -p 9000:9000 nccchat:latest
```

---

## Connecting to the Chat

Connect with any standard Telnet client (e.g., `telnet`, PuTTY in Telnet mode, SyncTERM, or NetTerm):

```bash
telnet localhost 9000
```

> **Note:** When running in Docker behind a NAT bridge, multiple connections from the same host machine may appear from the same Docker gateway IP and trigger the server's one-connection-per-IP limit. Connections from distinct client IPs work normally.

---

## Chat Commands

### General Commands
| Command | Description |
| --- | --- |
| `.h` | Show help menu |
| `.hc` | Show channel commands help |
| `.s` / `.sx` | Show list of online users, channels, and flags (`A`/`U`/`G`/`O`/`P`) |
| `.x` | Exit chat |
| `.t` | Toggle timestamp prefix before each line |
| `.re <passwd>` | Register your current username (min. 3 chars; first user becomes Admin) |
| `.li <passwd>` | Log in with your registered password |
| `.ns <text>` | Set normal speech verb (default: `says`, max 20 chars) |
| `.nw <text>` | Set whisper verb (default: `whispers`, max 20 chars) |
| `.co` | Toggle ANSI whisper highlighting on/off (default: on) |
| `.ac` | Show ANSI color code table |
| `.cw <b,bg,fg>` | Set whisper highlight color from `.ac` table (e.g. `.cw 1,44,37`) |
| `!<no> <msg>` | Send a private whisper to user slot `<no>` |
| `<no>[TAB]` | Replace typed slot number `<no>` with `<username>: ` |

### Channel Commands
| Command | Description |
| --- | --- |
| `.cr <name>` | Create a new channel (max 30 chars, registered users) |
| `.c <no>[,<pw>]` | Switch to channel `<no>` (`0` = Lobby), with password if protected |
| `.p <passwd>` | Set a channel password *(Channel OP only)* |
| `.un` | Remove channel password protection *(Channel OP only)* |
| `.in <userid>` | Invite a user to your channel, including password if set *(Channel OP only)* |
| `.dc <userid>` | Drop a user from your channel back to Lobby *(Channel OP only)* |
| `.cm <userid>` | Transfer Channel OP rights to another user in your channel *(Channel OP only)* |

### Admin Commands
| Command | Description |
| --- | --- |
| `.ad <username>` | Grant Admin permissions to a registered user |
| `.du <number>` | Drop (disconnect) a user from the chat server |

---

## Credits

- **Original BBS concept (ANSI C, SCO UNIX OpenDesktop, ~1991–1993) & C# recreation (2011–2012):** Niels Huesken
- **Extensions:** Markus Feilen
