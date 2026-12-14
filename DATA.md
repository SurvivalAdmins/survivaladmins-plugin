# What the plugin sends, and where

Short version: game events and player positions from **your** server go to **one** place, the SurvivalAdmins API in Germany. Every request is signed. The dashboard can never connect into your server; the plugin asks for pending commands and only runs the fixed set listed below.

## Where data goes

| Destination | What | Why |
|---|---|---|
| `api.survivaladmins.aurexion.de` (netcup, Germany) | everything listed below | the service itself |
| `api.qrserver.com` | only the Discord invite link of your server, to draw a QR code | only if you turn on the Discord gate; the player's game client loads that image |
| `survivaladmins.aurexion.de` | nothing is sent; the game client loads the logo image | in-game cards (welcome, Discord gate) |

No analytics, no tracking, no other third parties. The plugin does nothing until `server_code` and `shared_secret` are set.

## How it is sent

- HTTPS, every request signed with **HMAC-SHA256** over timestamp + server code + body, using your shared secret. Requests whose timestamp is more than 60 s off are rejected.
- Events are batched every 2 s; positions every 10 s; one poll for pending commands every 2 s.

## What is sent (by config category)

| Category | Events | Personal data in it |
|---|---|---|
| `connection` | connect, disconnect, kick, ban, unban | SteamID, name, **IP address on connect** (for VPN check and ban evasion), ban reason |
| `chat` | chat messages (global/team), blocked messages | SteamID, name, message text |
| `combat` | kills, wounds, damage summary | SteamIDs and names of both players, weapon, distance |
| `loot` | boxes opened/destroyed, items taken/dropped/picked up, item links, inventory snapshot when an admin opens a player's inventory | SteamID, name, item, amount, position |
| `entity` | built, upgraded, demolished, doors, tool cupboard auth/clear, team join/leave/kick | SteamID, name, owner, position, team |
| `raid` | explosives used, entities destroyed, raid damage (bucketed per 3 s) | attacker, building owner, position |
| `admin` | admin commands, F7 reports, items given, warnings acknowledged | SteamIDs, names, report text |
| `players` | positions for the live map | SteamID, name, position, health, team, sleeping/wounded |
| `farming` | gathered resources (summed) | SteamID, amounts |
| `anticheat` | violation counters and shooting statistics (summed) | SteamID, counters |

Plus, independent of categories: wipe detection, server info (name, map seed/size, player count, plugin version), the rendered map image once per wipe, the admin list, and the results of commands.

Turn a category off in `oxide/config/SurvivalAdmins.json` and its hooks are not registered at all.

## Commands the dashboard can trigger

Only these, each one written to the team log in the dashboard with who did it:

`kick`, `ban`, `unban`, `soft_warn`, `hard_warn`, `global_warn`, `chat_mute`, `chat_unmute`, `give_item`, `inspect_player`, `inspect_container`, `locate_item`, `grant_owner`, `grant_moderator`, `remove_admin`, `welcome_test` (and the starter-kit rockets `rocket_basic/fire/hv`).

There is **no** generic console or code execution path through the plugin.

## How long it is kept

Free: newest 1,000 events per event type and server, Pro: 30,000, in any case **at most 30 days**. Position history (Pro time travel) 7 days. Database backups 14 days. Full list: [privacy policy, section 10](https://survivaladmins.aurexion.de/datenschutz).

## Who is responsible

For the players on your server **you** (the server owner) are the controller; SurvivalAdmins processes the data on your behalf under a [data processing agreement (Art. 28 GDPR)](https://survivaladmins.aurexion.de/avv). Tell your players, for example in your server rules or description, that you use SurvivalAdmins.
