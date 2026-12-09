# PVZHE Fusion Coop (Radmin VPN)

An English Radmin VPN co-op enhancement mod (`FusionCoopRadmin.pmod`) for **Plants vs. Zombies: Hybrid Edition Remastered (`0.34.0 C# / Godot`)**.

## Features

- **Main Menu Shortcut & Global Hotkey (`F8`)**: Adds a **Co-op (Radmin) [F8]** button directly on the main menu and lets you toggle the co-op lobby from any screen.
- **Automatic Radmin VPN IP Detection**: Automatically scans your network interfaces for Radmin VPN (`26.x.x.x`) and provides 1-click IP copying (and auto-copies when hosting).
- **Clean English UI**: Natural English labels, statuses, notifications, and player roster.
- **Recent Friends History**: Saves your last 4 connected host endpoints (`user://fusion_coop_radmin_history.txt`) for 1-click rejoining.
- **Low-Latency ENet Mode** *(enabled by default)*:
  - Uncapped ENet host bandwidth (`BandwidthLimit(0, 0)`)
  - Per-frame `ENetConnection.Flush()` so plant/shovel/cursor packets are pushed immediately instead of waiting for the next service tick
  - Fast 200 ms ENet keepalive (`PingInterval(200)`) and resilient timeout/throttle settings for Radmin VPN UDP tunnels
  - Live ENet RTT (ms) and packet loss (%) telemetry in the HUD
- **In-Game Co-op HUD & Live Chat (`F9`)**: Collapsible corner HUD showing player count, ping, packet loss, and a non-blocking TCP chat channel (port `7779`) that works both in menus and during levels.

## Installation

1. Download **`FusionCoopRadmin.pmod`** from [Releases](../../releases/latest).
2. Open the game -> **Mod Management** -> **Install Mod** -> select `FusionCoopRadmin.pmod`, enable it, and restart the game.
   *(Or drop `FusionCoopRadmin.pmod` into `%APPDATA%\Godot\app_userdata\植物大战僵尸杂交版\Mods\` and enable it in Mod Management.)*
3. **All players must have the exact same `.pmod` installed and enabled** (PVZHE verifies mod compatibility before starting a multiplayer match).

## How to Play via Radmin VPN

1. Both you and your friends join the same **Radmin VPN** network.
2. **Host**: Press **Co-op (Radmin) [F8]** -> **Host Room** (your `26.x.x.x:7777` address is automatically copied to your clipboard).
3. **Friend(s)**: Press **Co-op (Radmin) [F8]** -> **Paste** -> **Join**.
4. **Host**: Click **Select Level** and pick any level (Adventure, Challenge, Survival, etc.) — the game starts for everyone together.

## Controls & Ports

- `F8` — Open / close the Radmin VPN Co-op window (`Esc` also closes it)
- `F9` — Collapse / expand the in-game Co-op Chat HUD
- `7777` (UDP, fallback `7778`) — Game ENet multiplayer traffic
- `7779` (TCP) — Optional in-game co-op chat sideband
