# SurvivalAdmins plugin for Rust (Oxide/uMod)

Server side of [SurvivalAdmins](https://survivaladmins.aurexion.de), a web dashboard and iPhone app for running Rust servers: live map with time travel, logs, raids, reports, penalty catalog, anticheat score, team roles and push notifications.

This repository holds **the plugin source exactly as it is shipped**, so you can read what it does before you install it. The backend is not part of it.

**What data goes where:** see [DATA.md](DATA.md).

## Install

1. Create an account on [survivaladmins.aurexion.de](https://survivaladmins.aurexion.de) and add your server. You get a **server code** and a **shared secret**.
2. Put `SurvivalAdmins.cs` into `oxide/plugins/`.
3. Open `oxide/config/SurvivalAdmins.json` and set `server_code` and `shared_secret`.
4. `oxide.reload SurvivalAdmins`. The dashboard shows the server as online within a few seconds.

You can always download the newest version from the dashboard (Settings > Plugin). The version in the `[Info]` line is the one in this repository.

## Config

| Key | Default | Meaning |
|---|---|---|
| `server_code`, `shared_secret` | `REPLACE-ME` | From the dashboard. Nothing is sent while these are unset. |
| `api_base_url` | `https://api.survivaladmins.aurexion.de` | Where events go. |
| `categories.*` | all `true` | Turn whole event groups off: `connection`, `chat`, `combat`, `loot`, `entity`, `admin`, `raid`, `players`, `farming`, `anticheat`. Nothing of a disabled group leaves the server, not even when the dashboard asks for it. |
| `sync_staff_and_bans` | `true` | Sends the owner/moderator list and the active bans with their notes to the dashboard. |
| `allow_remote_role_changes` | `false` | Lets the dashboard grant and remove owner/moderator, and ban somebody who has one of these roles. |
| `allow_remote_item_grants` | `false` | Lets the dashboard put items into a player's inventory. |
| `allow_starter_kits` | `false` | Gives every player the kit set in the dashboard, once per wipe. |
| `position_interval_seconds` | `10` | How often player positions are sent (live map). |
| `flush_interval_seconds`, `flush_max_batch` | `2`, `200` | Event batching. At least 0.5 seconds, 1 to 500 events. |
| `map_render_enabled`, `map_render_resolution` | `true`, `3072` | Renders the map image once per wipe for the live map. |

The last four switches (`sync_staff_and_bans` and the three `allow_...`) can only be changed in this file, never from the dashboard. If the dashboard asks for something that is off, the plugin refuses and the dashboard shows why.

**Updating from a version before 26.12.22:** a server that is already set up gets all four as `true`, so nothing stops working, and the plugin says so once in the console. Set them to `false` and reload the plugin if you don't want them.

## Free and Pro

Everything is free of charge, there is nothing to buy. Pro is given to a server on request in the dashboard.

| | Free | Pro |
|---|---|---|
| Servers per account | 1 | 3 |
| Stored events per type | 10,000 | 30,000 |
| Logs, raids, statistics, live map, RCON console | yes | yes |
| Kick, ban, warnings, chat mutes, penalty catalog, F7 reports | yes | yes |
| Anticheat score, Discord bot, required Discord linking, webhooks, welcome screen | yes | yes |
| Player notes, linked accounts, team access for other admins | no | yes |
| Inventory view, giving items, item origin, starter kit | no | yes |
| Time travel on the map, Discord polls, scheduled global warnings | no | yes |

The plugin file is the same for both.

## Console and chat

- Console: `sa.raidstatus`, `sa.raidtest`, `sa.rendermap`
- Chat: `/salink <code>` (Discord link, only if the server owner turned that on)

## License

Source available, **not open source**: you may read and audit it and run it together with the SurvivalAdmins service. No redistribution, resale or pointing it at another backend without written permission. See [LICENSE](LICENSE).

## Contact

support@aurexion.de · Privacy policy: [survivaladmins.aurexion.de/datenschutz](https://survivaladmins.aurexion.de/datenschutz) · Data processing agreement: [survivaladmins.aurexion.de/avv](https://survivaladmins.aurexion.de/avv)

---

**Deutsch:** Das ist der Quelltext des SurvivalAdmins-Plugins, genau so wie er ausgeliefert wird. Welche Daten wohin gehen, steht in [DATA.md](DATA.md). Betrieben aus Deutschland, Server in Deutschland (netcup).
