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
| `categories.*` | all `true` | Turn whole event groups off: `connection`, `chat`, `combat`, `loot`, `entity`, `admin`, `raid`, `players`, `farming`, `anticheat`. Hooks of a disabled group are not even registered. |
| `position_interval_seconds` | `10` | How often player positions are sent (live map). |
| `flush_interval_seconds`, `flush_max_batch` | `2`, `200` | Event batching. |
| `map_render_enabled`, `map_render_resolution` | `true`, `3072` | Renders the map image once per wipe for the live map. |

## Console and chat

- Console: `sa.raidstatus`, `sa.raidtest`, `sa.rendermap`
- Chat: `/salink <code>` (Discord link, only if the server owner turned that on)

## License

Source available, **not open source**: you may read and audit it and run it together with the SurvivalAdmins service. No redistribution, resale or pointing it at another backend without written permission. See [LICENSE](LICENSE).

## Contact

support@aurexion.de · Privacy policy: [survivaladmins.aurexion.de/datenschutz](https://survivaladmins.aurexion.de/datenschutz) · Data processing agreement: [survivaladmins.aurexion.de/avv](https://survivaladmins.aurexion.de/avv)

---

**Deutsch:** Das ist der Quelltext des SurvivalAdmins-Plugins, genau so wie er ausgeliefert wird. Welche Daten wohin gehen, steht in [DATA.md](DATA.md). Betrieben aus Deutschland, Server in Deutschland (netcup).
