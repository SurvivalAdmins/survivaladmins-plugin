# What the plugin sends, and where

Short version: game events and player positions from **your** server go to **one** place, the SurvivalAdmins API in Germany. Every request is signed. The plugin opens no port; it asks the API for pending commands and only runs the fixed set listed below. What the dashboard may do beyond moderation is decided by switches in your own config file.

## Where data goes

| Destination | What | Why |
|---|---|---|
| `api.survivaladmins.aurexion.de` (netcup, Germany) | everything listed below | the service itself |
| `survivaladmins.aurexion.de` (delivered through Cloudflare) | nothing is sent by the plugin | logo image on the in-game cards |

**Images on in-game cards.** The welcome card and the Discord card show a logo (`survivaladmins.aurexion.de`), the Discord card also a QR code of your invite link (`api.survivaladmins.aurexion.de/qr/discord.png`). Rust game clients load such images themselves. The website is delivered through **Cloudflare**, the API runs directly on our server in Germany. Both see the **IP address of the player** who has the card open, as with any image on the web. If you use neither the welcome screen nor required Discord linking, no client loads anything. Up to 26.12.18 the QR code came from `api.qrserver.com`; that service is no longer used.

**Version header.** Every request carries the plugin version, so the API can answer older plugins correctly and the dashboard can show that a newer one exists. The plugin doesn't check for updates, doesn't download anything and shows no update messages.

No analytics, no tracking, no third parties apart from Cloudflare for the logo. The plugin does nothing until `server_code` and `shared_secret` are set.

## How it is sent

- HTTPS, every request signed with **HMAC-SHA256** over timestamp + server code + body, using your shared secret. Requests whose timestamp is more than 60 s off are rejected.
- Events are batched every 2 s; positions every 10 s; one poll for pending commands every 2 s.

## What is sent (by config category)

| Category | Events | Personal data in it |
|---|---|---|
| `connection` | connect, disconnect, kick, ban, unban | SteamID, name, **IP address on connect, ban and unban** (for VPN check and ban evasion), ban reason |
| `chat` | chat messages (global/team), blocked messages | SteamID, name, message text |
| `combat` | kills, wounds, damage summary | SteamIDs and names of both players, weapon, distance |
| `loot` | boxes opened/destroyed, items taken/dropped/picked up, item links, inventory snapshot when an admin opens a player's inventory | SteamID, name, item, amount, position |
| `entity` | built, upgraded, demolished, doors, tool cupboard auth/clear, team join/leave/kick | SteamID, name, owner, position, team |
| `raid` | explosives used, entities destroyed, raid damage (bucketed per 3 s) | attacker, building owner, position |
| `admin` | console commands of owners and moderators, F7 reports, items given, warnings acknowledged | SteamIDs, names, report text. Of a console command only the **name** is sent. Arguments are sent for a fixed list of vanilla commands only: kick, ban, unban, mute, owner/moderator, teleport, `inventory.give*`, `entity.spawn*`, `env.time`. Arguments of any other command, including those of other plugins, stay on your server |
| `players` | positions for the live map | SteamID, name, position, health, team, sleeping/wounded |
| `farming` | gathered resources (summed) | SteamID, amounts |
| `anticheat` | violation counters and shooting statistics (summed) | SteamID, counters |

**Staff and bans** (`sync_staff_and_bans`, on by default): SteamID, name and role of every owner and moderator, on change and at least every 10 minutes. SteamID, name and **ban notes** of every active ban when the plugin starts, and bans and unbans made in the server console. The dashboard needs this for its staff and ban lists. Switched off, none of it is sent; bans made in the console are then missing in the dashboard, and after a console unban you also have to unban in the dashboard.

Always sent, because the service does not work without it: wipe detection, map seed and size, plugin version, the rendered map image once per wipe (`map_render_enabled`), the results of commands, and with required Discord linking the SteamID of a joining player to ask whether he is linked, and the code he types with `/salink`.

A category that is off in `oxide/config/SurvivalAdmins.json` never leaves the server. That is checked in one place, right before an event is queued, so it also holds for things the dashboard asks for: with `loot` off, inventory view, box view and item search are refused.

## Commands the dashboard can trigger

Only these, each one written to the team log in the dashboard with who did it:

| Commands | Needs |
|---|---|
| `kick`, `ban`, `unban`, `soft_warn`, `hard_warn`, `global_warn`, `chat_mute`, `chat_unmute`, `welcome_test` | nothing, this is the moderation itself |
| `inspect_player`, `inspect_container`, `locate_item` | category `loot` on |
| `grant_owner`, `grant_moderator`, `remove_admin`, and `ban` on an owner or moderator | `allow_remote_role_changes`, **off** by default |
| `give_item` | `allow_remote_item_grants`, **off** by default |
| starter kit (no command, the item list comes with the poll) | `allow_starter_kits`, **off** by default |

`unban` only ever removes a ban. An owner or moderator entry in `users.cfg` is left alone.

There is **no** generic console or code execution path through the plugin. (The RCON console in the dashboard is separate: it works only if you store your RCON password there, and does not use the plugin.)

## Welcome and Discord screen

While one of these cards is open the player is frozen and can't deal damage, build, loot, pick up, mount or use items. Explosives and rockets he uses meanwhile are removed. He can't be hurt for the first 5 minutes; after that damage counts again, even if the card is still open. Rejoining does not start new 5 minutes within an hour. If required Discord linking is switched off in the dashboard, every open Discord card closes within seconds.

## How long it is kept

Free: newest 10,000 events per event type and server, Pro: 30,000, in any case **at most 30 days**. Position history (Pro time travel) 7 days. Database backups 14 days. Full list: [privacy policy, section 10](https://survivaladmins.aurexion.de/datenschutz).

## Who is responsible

For the players on your server **you** (the server owner) are the controller; SurvivalAdmins processes the data on your behalf under a [data processing agreement (Art. 28 GDPR)](https://survivaladmins.aurexion.de/avv). Tell your players, for example in your server rules or description, that you use SurvivalAdmins.
