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
- **Modernization (.NET 10, SSH & Docker):** Migrated from Mono / `Mono.Data.Sqlite` to **.NET 10** and `Microsoft.Data.Sqlite`, with salted PBKDF2 password hashing, RFC 854 Telnet IAC handling, multi-byte ANSI CSI/SS3 escape-sequence filtering (arrow/function keys), built-in **SSH access** on a second port (via `FxSsh` with persisted host keys), deadlock-free concurrency, graceful `SIGTERM`/`SIGINT` shutdown, and Docker / Docker Compose support.

---

## Features & Classic Mechanics

- **Dual Telnet & SSH access:** Connect via classic Telnet (port `9000`) or SSH (port `2222`) using any username (`ssh alice@localhost -p 2222`). Both transports share the exact same chat server, rooms, whispers, user list, and SQLite database.
- **Authentic terminal behavior:** Negotiates binary/server-echo mode over Telnet (and raw PTY mode over SSH) so incoming chat lines cleanly backspace over your active input buffer, print the new message, and redraw what you were typing without garbling your prompt. Multi-byte ANSI escape sequences (arrow keys, Home/End, Delete, F1–F12) are filtered cleanly.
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

# Run on default ports (Telnet 9000, SSH 2222)
dotnet run

# Run on custom ports (Telnet 9001, SSH 2223; pass 0 to disable SSH)
dotnet run -- 9001 2223
```

### Configuration (`appsettings.json` & Environment Variables)

SSH, IRC, and Web transport defaults live in [appsettings.json](appsettings.json) (environment variables take precedence over `appsettings.json`):

```json
{
  "Ssh": {
    "IdleTimeoutSeconds": 1800,
    "KeepaliveIntervalSeconds": 15
  },
  "Irc": {
    "Port": 6667,
    "TlsPort": 0,
    "ServerName": "nccchat.local",
    "AutoJoinLobby": true,
    "PingIntervalSeconds": 60,
    "IdleTimeoutSeconds": 0,
    "FloodBurst": 15,
    "FloodLinesPerSecond": 3,
    "MaxPendingConnections": 32
  },
  "Web": {
    "Port": 8080,
    "Domain": "",
    "Hostname": "",
    "Fqdn": "",
    "EnableHsts": true,
    "EnforceCanonicalHost": false,
    "PingIntervalSeconds": 30,
    "IdleTimeoutSeconds": 1800,
    "MaxPendingConnections": 32,
    "FloodBurst": 15,
    "FloodLinesPerSecond": 3,
    "TrustedProxies": "",
    "AllowedOrigins": ""
  }
}
```

| Variable | Default | Description |
| --- | --- | --- |
| `CHAT_PORT` | `9000` | Telnet TCP listening port (overridden by 1st CLI argument) |
| `CHAT_SSH_PORT` | `2222` | SSH TCP listening port (overridden by 2nd CLI argument; set to `0` or `off` to disable SSH) |
| `CHAT_IRC_PORT` | `6667` | IRC TCP listening port (overridden by 3rd CLI argument; set to `0` or `off` to disable plain IRC) |
| `CHAT_IRC_TLS_PORT` | `0` (disabled) | Optional IRC-over-TLS listening port (e.g. `6697`; auto-generates and persists `irc_tls_cert.pem`/`irc_tls_key.pem` if no cert path is given) |
| `CHAT_IRC_TLS_CERT_PATH` | *(auto-generated)* | Path to PEM certificate or `.pfx`/`.p12` file for IRC TLS |
| `CHAT_IRC_TLS_KEY_PATH` | *(auto-generated)* | Path to PEM private key file for IRC TLS (optional for `.pfx` or combined PEM) |
| `CHAT_IRC_TLS_CERT_PASSWORD` | *(empty)* | Password for `.pfx`/`.p12` IRC TLS certificate |
| `CHAT_IRC_TLS_CERT_DIR` | `CHAT_SSH_KEY_DIR` or DB dir | Directory where auto-generated IRC TLS PEM files are persisted |
| `CHAT_DB_PATH` | `chat.db` | Path to the SQLite database file (parent directories are created automatically) |
| `CHAT_SSH_KEY_DIR` | Directory of `CHAT_DB_PATH` (or `.`) | Directory where auto-generated `ssh_host_ecdsa_key.pem` and `ssh_host_rsa_key.pem` host keys are persisted |
| `CHAT_SSH_IDLE_TIMEOUT` | `1800` (from `appsettings.json`) | SSH inactivity timeout in seconds before disconnecting an idle client; set to `0`, `off`, or `disabled` for no idle timeout (also supports `Ssh__IdleTimeoutSeconds`) |
| `CHAT_SSH_KEEPALIVE_INTERVAL` | `15` (from `appsettings.json`) | Interval in seconds between SSH `keepalive@openssh.com` probes (min `5`, or `0`/`off` to disable; also supports `Ssh__KeepaliveIntervalSeconds`) |
| `CHAT_IRC_SERVER_NAME` | `nccchat.local` | Server hostname reported in IRC numerics and `PONG` replies (also supports `Irc__ServerName`) |
| `CHAT_IRC_AUTO_JOIN_LOBBY` | `true` | Automatically join newly registered IRC clients into `#Lobby` (also supports `Irc__AutoJoinLobby`) |
| `CHAT_IRC_PING_INTERVAL` | `60` | Interval in seconds between server-side IRC `PING` keepalives (min `5`, or `0`/`off` to disable; also supports `Irc__PingIntervalSeconds`) |
| `CHAT_IRC_IDLE_TIMEOUT` | `0` | IRC inactivity timeout in seconds (`0` / `off` = disabled; also supports `Irc__IdleTimeoutSeconds`) |
| `CHAT_IRC_FLOOD_BURST` | `15` | Per-client IRC flood token bucket burst size (also supports `Irc__FloodBurst`) |
| `CHAT_IRC_FLOOD_RATE` | `3` | Per-client IRC flood refill rate in lines/sec (`0` / `off` = disabled; also supports `Irc__FloodLinesPerSecond`) |
| `CHAT_IRC_MAX_PENDING` | `32` | Maximum concurrent unregistered IRC handshakes (also supports `Irc__MaxPendingConnections`) |
| `CHAT_WEB_PORT` | `8080` | Built-in HTTP + WebSocket web frontend port (overridden by 4th CLI argument; set to `0` or `off` to disable; also supports `Web__Port`) |
| `CHAT_WEB_DOMAIN` | *(empty)* | Base website domain name, e.g. `example.com` (combined with `CHAT_WEB_HOSTNAME` into the public FQDN; also supports `Web__Domain`) |
| `CHAT_WEB_HOSTNAME` | *(empty)* | Optional website hostname/subdomain label, e.g. `chat` (`""` or `"@"` serves the apex `CHAT_WEB_DOMAIN`; also supports `Web__Hostname`) |
| `CHAT_WEB_FQDN` | *(composed from hostname + domain)* | Explicit full public website hostname (e.g. `chat.example.com`), overriding `CHAT_WEB_HOSTNAME` + `CHAT_WEB_DOMAIN` (also supports `Web__Fqdn`) |
| `CHAT_WEB_HSTS` | `true` | Emit `Strict-Transport-Security: max-age=31536000` on HTTPS requests (also supports `Web__EnableHsts`) |
| `CHAT_WEB_ENFORCE_HOST` | `false` (`true` in HTTPS Compose) | Reject requests whose `Host` header does not match the configured public host with `421` (exempts loopback `/healthz`; also supports `Web__EnforceCanonicalHost`) |
| `CHAT_WEB_PING_INTERVAL` | `30` | WebSocket keepalive interval in seconds (`min 5`, or `0`/`off` to disable; also supports `Web__PingIntervalSeconds`) |
| `CHAT_WEB_IDLE_TIMEOUT` | `1800` | Web inactivity timeout in seconds (`0` / `off` = disabled; also supports `Web__IdleTimeoutSeconds`) |
| `CHAT_WEB_TRUSTED_PROXIES` | *(empty — disabled)* | Comma-separated proxy IPs/CIDRs (e.g. `172.29.0.2,127.0.0.1,::1`) allowed to forward `X-Forwarded-For` / `X-Forwarded-Proto` from a reverse proxy such as Caddy or `nginx` |
| `CHAT_WEB_ALLOWED_ORIGINS` | *(same-origin)* | Optional comma-separated list of allowed WebSocket `Origin` hosts/URLs (defaults to matching the request `Host` and requiring `https://` over HTTPS) |
| `CHAT_WEB_FLOOD_BURST` | `15` | Per-client WebSocket flood token bucket burst size (also supports `Web__FloodBurst`) |
| `CHAT_WEB_FLOOD_RATE` | `3` | Per-client WebSocket flood refill rate in messages/sec (`0` / `off` = disabled; also supports `Web__FloodLinesPerSecond`) |
| `CHAT_WEB_MAX_PENDING` | `32` | Maximum concurrent unauthenticated WebSocket handshakes (also supports `Web__MaxPendingConnections`) |
| `CHAT_ACME_EMAIL` | *(empty)* | *(HTTPS Compose / Caddy)* Optional contact email for Let's Encrypt certificate expiry notices |
| `CHAT_ACME_CA` | *(Let's Encrypt production)* | *(HTTPS Compose / Caddy)* Optional ACME directory URL (e.g. Let's Encrypt staging URL for dry-run testing) |
| `CHAT_HTTPS_LOCAL_TLS` | `false` | *(HTTPS Compose / Caddy)* Set `true` for offline/local HTTPS testing with Caddy's internal CA (e.g. `CHAT_WEB_FQDN=localhost`) |
| `CHAT_HTTPS_BIND` | *(empty — all interfaces)* | *(HTTPS Compose / Caddy)* Optional IP address(es) for Caddy to bind exclusively (useful in `network_mode: host` on multi-IP hosts) |

---

## Running with Docker

Prebuilt images are available on Docker Hub at [`monarch75/nccchat`](https://hub.docker.com/r/monarch75/nccchat) (`latest` and `1.6.1`).

### Quickstart (Docker Compose)

#### 1. Local / Plain HTTP (`http://localhost:8080`)
```bash
git clone <your-repo-url> nccchat && cd nccchat
docker compose up -d
```
- Exposes Telnet (`9000`), SSH (`2222`), IRC (`6667`), IRC-TLS (`6697`), and Web (`8080`).
- Persists `chat.db`, SSH host keys, and IRC TLS certificates in the `nccchat_data` Docker volume.

#### 2. Public HTTPS with Let's Encrypt (`https://<hostname>.<domain>`)
1. Point your DNS `A` (IPv4) and/or `AAAA` (IPv6) record to your host and allow inbound TCP `80`, TCP `443`, and UDP `443`.
2. Create `.env` from [.env.https.example](.env.https.example):
   ```bash
   cp .env.https.example .env
   ```
   Edit `.env` with your domain and hostname (leave `CHAT_WEB_HOSTNAME` empty or `@` for the apex domain):
   ```env
   CHAT_WEB_DOMAIN=example.com
   CHAT_WEB_HOSTNAME=chat
   CHAT_ACME_EMAIL=admin@example.com
   ```
3. Start `nccchat` + the lightweight `caddy:2-alpine` HTTPS frontend:
   ```bash
   docker compose -f docker-compose.yml -f docker-compose.https.yml up -d
   ```
4. Check status and logs:
   ```bash
   docker compose -f docker-compose.yml -f docker-compose.https.yml ps
   docker compose -f docker-compose.yml -f docker-compose.https.yml logs -f
   ```
   To update to a newer image later or stop cleanly:
   ```bash
   docker compose -f docker-compose.yml -f docker-compose.https.yml pull
   docker compose -f docker-compose.yml -f docker-compose.https.yml up -d
   docker compose -f docker-compose.yml -f docker-compose.https.yml down
   ```

### Docker Compose (Recommended)

By default, [docker-compose.yml](docker-compose.yml) uses `monarch75/nccchat:latest` and mounts a named Docker volume (`nccchat_data`) at `/data` so your SQLite database (`/data/chat.db`), generated SSH host keys (`/data/ssh_host_*_key.pem`), and IRC TLS certificate (`/data/irc_tls_*.pem`) persist across restarts and updates:

```bash
# Pull from Docker Hub and start in the background (Telnet: 9000, SSH: 2222, IRC: 6667, IRC TLS: 6697)
docker compose up -d

# Or build locally from source and start
docker compose up -d --build

# Or expose on custom host ports
CHAT_PORT=9001 CHAT_SSH_PORT=2223 CHAT_IRC_PORT=6668 CHAT_IRC_TLS_PORT=6698 docker compose up -d

# View logs
docker compose logs -f

# Stop cleanly (handles SIGTERM)
docker compose down
```

#### Database & Certificate Persistence Options
- **Named Docker volume (default):** Keeps `nccchat_data:/data` in `docker-compose.yml` (and shared by Caddy in `docker-compose.https.yml`). `chat.db`, SSH host keys, IRC TLS certificates, and Let's Encrypt certificates (`/data/caddy/`) all survive `docker compose down` (use `docker compose down -v` to delete the volume).
- **Host bind mount:** Replace `- nccchat_data:/data` with `- ./data:/data` in `docker-compose.yml` (and in `docker-compose.https.yml` for `caddy`) to store all data and certificates directly in a local `./data` directory.
- **Ephemeral (no persistence):** Remove or comment out the `volumes:` section in `docker-compose.yml` (not recommended with Let's Encrypt, as re-issuing certificates on every restart can hit ACME rate limits).

### Integrated HTTPS with Let's Encrypt (Docker Compose + Caddy)

To expose the web frontend over automatic Let's Encrypt HTTPS/WSS on ports **`80`** and **`443`** with a configurable domain and hostname, layer [docker-compose.https.yml](docker-compose.https.yml) on top of `docker-compose.yml`:

1. Point your DNS `A` (and optionally `AAAA`) record for `<hostname>.<domain>` (e.g. `chat.example.com`) to your server and open inbound TCP `80`, TCP `443`, and UDP `443`.
2. Copy [.env.https.example](.env.https.example) to `.env` and configure your domain and hostname:
   ```bash
   cp .env.https.example .env
   # Example .env:
   #   CHAT_WEB_DOMAIN=example.com
   #   CHAT_WEB_HOSTNAME=chat
   #   CHAT_ACME_EMAIL=admin@example.com
   ```
   *(Leave `CHAT_WEB_HOSTNAME` empty or `@` to serve the apex domain directly, or set `CHAT_WEB_FQDN` to override both.)*
3. Start the stack (builds/uses `nccchat` alongside the lightweight `caddy:2-alpine` frontend, keeps port `8080` private on an internal network, and persists Let's Encrypt certificates in the same `nccchat_data` volume under `/data/caddy/`):
   ```bash
   docker compose -f docker-compose.yml -f docker-compose.https.yml up -d
   ```

> **Tip (Staging Dry-Run):** Set `CHAT_ACME_CA=https://acme-staging-v02.api.letsencrypt.org/directory` in `.env` first to verify DNS and port forwarding without consuming Let's Encrypt production rate limits, then remove `CHAT_ACME_CA` and restart for a production certificate.

> **Linux IPv6 Real-IP Preservation (`network_mode: host`):** On Linux hosts serving visitors over IPv6 (`AAAA` DNS records), Docker's default IPv4 bridge SNATs incoming IPv6 connections through `docker-proxy`, which can cause IPv6 visitors to collide on `nccchat`'s one-connection-per-IP check. See [docs/web/phase-3-hardening-https-and-deploy.md](docs/web/phase-3-hardening-https-and-deploy.md) for the ready-to-use `network_mode: host` override for Caddy that preserves native IPv4 and IPv6 client addresses.

### Standalone Docker CLI

```bash
# Run directly from Docker Hub with persistent named volume (Telnet: 9000, SSH: 2222, IRC: 6667, IRC TLS: 6697, Web: 8080)
docker run -d --name nccchat --restart always \
  -p 9000:9000 -p 2222:2222 -p 6667:6667 -p 6697:6697 -p 8080:8080 \
  -v nccchat_data:/data \
  monarch75/nccchat:latest

# Or run without persistence
docker run -d --name nccchat -p 9000:9000 -p 2222:2222 -p 6667:6667 -p 6697:6697 monarch75/nccchat:latest

# Or build locally
docker build -t monarch75/nccchat:latest .
```

---

## Connecting to the Chat

**Via Web Browser** (Desktop & Mobile, Dark/Light mode):
```text
http://localhost:8080  (or https://<hostname>.<domain> via docker-compose.https.yml)
```

**Via Telnet** (e.g., `telnet`, PuTTY in Telnet mode, SyncTERM, or NetTerm):
```bash
telnet localhost 9000
```

**Via SSH** (accepts any username; no SSH password required — use `.re` / `.li` inside chat for registered accounts):
```bash
ssh alice@localhost -p 2222
```

**Via IRC** (e.g., AdiIRC, mIRC, HexChat, Irssi, WeeChat):
```text
Server: localhost
Port:   6667 (plain) or +6697 (TLS)
```
You are automatically joined to `#Lobby` and share channels, whispers (`/msg <nick>`), and accounts live with Telnet and SSH users:
- **Register / Log in:** `/msg NickServ REGISTER <password>`, `/msg NickServ IDENTIFY <password>`, or supply your password as the IRC server password (`PASS`).
- **Channels:** `/join #MyRoom [password]` creates or joins a room (automatically parting your previous room to match `nccchat`'s single-channel model); `/part #MyRoom` returns you to `#Lobby`; `/list` shows all active rooms.
- **Channel OP:** `/mode #MyRoom +k <password>`, `/mode #MyRoom -k`, `/mode #MyRoom +o <nick>`, `/kick #MyRoom <nick>`, `/invite <nick> #MyRoom`.
- **Users & Admin:** `/msg ChatServ USERS`, `/msg ChatServ ADMIN <user>`, `/msg ChatServ DROP <nick|slot>` (or `/kill <nick>`).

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
