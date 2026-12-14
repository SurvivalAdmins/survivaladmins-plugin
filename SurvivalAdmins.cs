// SurvivalAdmins.cs
// Rust/Oxide plugin, server side of https://survivaladmins.aurexion.de
//
// (c) 2026 Daniel Hein / Aurexion. Proprietary, all rights reserved.
// This file may only be used together with the SurvivalAdmins service.
// No redistribution, no resale, no repointing at another backend without
// written permission. Keep this header and the [Info] attribution intact.
// No warranty. support@aurexion.de
//
// How it works:
//   - hooks turn gameplay into events. they collect in a buffer that is posted
//     to /ingest every 2s (sooner once 200 pile up). raid hits are bucketed
//     first, player positions go out on their own timer
//   - the dashboard never calls in. we poll /pending-commands every 2s, and the
//     answer also carries the welcome, discord gate and starter kit config, the
//     anticheat switch and the newest plugin version
//   - every request is HMAC-SHA256 signed over timestamp + server_code + body
//   - oxide/data/SurvivalAdmins*.json keep mutes, welcome acks, discord links,
//     kit grants, the wipe fingerprint and the last map upload across reloads
//   - hooks only one category needs are dropped in Init and come back for the
//     enabled categories. OnItemAddedToContainer, OnEntityKill and the
//     anticheat hooks only run while something actually needs them
//   - items on the origin list (explosives, rockets, blueprints ...) keep their
//     item ids in the loot log as stacks too, and every split, merge and craft
//     sends an item_link, so the dashboard can follow a stack back to where it
//     came from. the list comes with the command poll (PRO)
//
// Console: sa.raidstatus, sa.raidtest, sa.rendermap    Chat: /salink <code>

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Oxide.Core;
using Oxide.Core.Libraries;
using Oxide.Core.Libraries.Covalence;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("SurvivalAdmins", "De4thpr0x4 (Aurexion)", "26.11.6")]
    [Description("Forwards Rust gameplay events to the SurvivalAdmins dashboard. Proprietary, see header.")]
    public class SurvivalAdmins : RustPlugin
    {
        #region Config

        private PluginConfig _config;
        private bool _configured;

        // oxide/config/SurvivalAdmins.json. server_code and shared_secret come
        // from the dashboard
        private class PluginConfig
        {
            [JsonProperty("api_base_url")]
            public string ApiBaseUrl { get; set; } = "https://api.survivaladmins.aurexion.de";

            [JsonProperty("map_render_enabled")]
            public bool MapRenderEnabled { get; set; } = true;

            // square png in px, clamped to 256..8192. 3072 is plenty for a 5000 m
            // map, more mostly costs upload time
            [JsonProperty("map_render_resolution")]
            public int MapRenderResolution { get; set; } = 3072;

            // main thread time the render may use per frame. lower is smoother but slower
            [JsonProperty("map_render_ms_per_frame")]
            public float MapRenderMsPerFrame { get; set; } = 4f;

            [JsonProperty("server_code")]
            public string ServerCode { get; set; } = "REPLACE-ME";

            [JsonProperty("shared_secret")]
            public string SharedSecret { get; set; } = "REPLACE-ME";

            [JsonProperty("flush_interval_seconds")]
            public float FlushIntervalSeconds { get; set; } = 2.0f;

            [JsonProperty("flush_max_batch")]
            public int FlushMaxBatch { get; set; } = 200;

            [JsonProperty("raid_aggregation_seconds")]
            public float RaidAggregationSeconds { get; set; } = 3.0f;

            [JsonProperty("position_interval_seconds")]
            public float PositionIntervalSeconds { get; set; } = 10.0f;

            [JsonProperty("command_poll_interval_seconds")]
            public float CommandPollIntervalSeconds { get; set; } = 2.0f;

            [JsonProperty("categories")]
            public CategoryFlags Categories { get; set; } = new CategoryFlags();
        }

        private class CategoryFlags
        {
            [JsonProperty("connection")] public bool Connection { get; set; } = true;
            [JsonProperty("chat")]       public bool Chat       { get; set; } = true;
            [JsonProperty("combat")]     public bool Combat     { get; set; } = true;
            [JsonProperty("loot")]       public bool Loot       { get; set; } = true;
            [JsonProperty("entity")]     public bool Entity     { get; set; } = true;
            [JsonProperty("admin")]      public bool Admin      { get; set; } = true;
            [JsonProperty("raid")]       public bool Raid       { get; set; } = true;
            [JsonProperty("players")]    public bool Players    { get; set; } = true;
            [JsonProperty("farming")]    public bool Farming    { get; set; } = true;
            [JsonProperty("anticheat")]  public bool Anticheat  { get; set; } = true;
        }

        protected override void LoadDefaultConfig()
        {
            _config = new PluginConfig();
            SaveConfig();
        }

        // also drops keys older versions wrote (the per endpoint urls,
        // raid_immediate_emit): they are not read and SaveConfig leaves them out
        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<PluginConfig>();
                if (_config == null) LoadDefaultConfig();
            }
            catch
            {
                PrintWarning("Config is invalid, writing defaults.");
                LoadDefaultConfig();
            }
            SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(_config, true);

        private string Url(string path) => (_config.ApiBaseUrl ?? "").TrimEnd('/') + path;

        #endregion

        #region Data shapes

        // one event as it goes to /ingest
        private class QueuedEvent
        {
            [JsonProperty("time")] public string At;
            [JsonProperty("event_type")] public string Type;
            [JsonProperty("category")] public string Category;
            [JsonProperty("steam_id")] public string SteamId;
            [JsonProperty("target_id")] public string TargetId;
            [JsonProperty("data")] public Dictionary<string, object> Data;
        }

        private class JsonPos
        {
            [JsonProperty("x")] public double X;
            [JsonProperty("y")] public double Y;
            [JsonProperty("z")] public double Z;
        }

        private class PlayerPosition
        {
            [JsonProperty("steam_id")] public string SteamId;
            [JsonProperty("username")] public string Username;
            [JsonProperty("x")] public double X;
            [JsonProperty("y")] public double Y;
            [JsonProperty("z")] public double Z;
            [JsonProperty("health")] public double Health;
            [JsonProperty("is_sleeping")] public bool IsSleeping;
            [JsonProperty("is_wounded")] public bool IsWounded;
            [JsonProperty("team_id")] public long TeamId;
        }

        // two ids as one dictionary key (attacker + entity, cupboard + player ...),
        // so the hot paths don't build "a|b" strings
        private struct PairKey : IEquatable<PairKey>
        {
            public readonly ulong A;
            public readonly ulong B;

            public PairKey(ulong a, ulong b)
            {
                A = a;
                B = b;
            }

            public bool Equals(PairKey other) => A == other.A && B == other.B;
            public override bool Equals(object obj) => obj is PairKey && Equals((PairKey)obj);
            public override int GetHashCode() => unchecked(A.GetHashCode() * 397) ^ B.GetHashCode();
        }

        private class PendingCommandsResponse
        {
            [JsonProperty("commands")] public List<PendingCommand> Commands;
            [JsonProperty("welcome")] public WelcomeConfig Welcome;
            [JsonProperty("starter_kit")] public StarterKitConfig StarterKit;
            [JsonProperty("discord_gate")] public DiscordGateConfig DiscordGate;
            [JsonProperty("latest_plugin_version")] public string LatestPluginVersion;
            [JsonProperty("anticheat")] public bool Anticheat;
            [JsonProperty("origin_items")] public List<string> OriginItems;
        }

        private class PendingCommand
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("command")] public string Command;
            [JsonProperty("target_steam_id")] public string Target;
            [JsonProperty("target_username")] public string TargetName;
            [JsonProperty("reason")] public string Reason;
            [JsonProperty("duration_seconds")] public long Duration;
        }

        private class WelcomeConfig
        {
            [JsonProperty("enabled")] public bool Enabled;
            [JsonProperty("title")] public string Title;
            [JsonProperty("body")] public string Body;
            [JsonProperty("button_label")] public string ButtonLabel;
        }

        private class DiscordGateConfig
        {
            [JsonProperty("enabled")] public bool Enabled;
            [JsonProperty("invite_url")] public string InviteUrl;
        }

        private class StarterKitItem
        {
            [JsonProperty("shortname")] public string Shortname;
            [JsonProperty("amount")] public int Amount;
            [JsonProperty("skin")] public ulong Skin;
        }

        private class StarterKitConfig
        {
            [JsonProperty("enabled")] public bool Enabled;
            [JsonProperty("items")] public List<StarterKitItem> Items = new List<StarterKitItem>();
        }

        // data files
        private class WelcomeFile
        {
            [JsonProperty("seen")] public List<string> Seen = new List<string>();
        }

        private class LinkedFile
        {
            [JsonProperty("linked")] public List<string> Linked = new List<string>();
        }

        private class MuteEntry
        {
            [JsonProperty("expires_at_utc")] public DateTime? ExpiresAtUtc;
            [JsonProperty("reason")] public string Reason;
        }

        private class MutesFile
        {
            [JsonProperty("mutes")] public Dictionary<string, MuteEntry> Mutes = new Dictionary<string, MuteEntry>();
        }

        private class WipeFingerprint
        {
            [JsonProperty("seed")] public uint Seed;
            [JsonProperty("size")] public uint Size;
            [JsonProperty("save_created_utc")] public DateTime SaveCreatedUtc;
        }

        private class KitGrantedFile
        {
            [JsonProperty("wipe_id")] public string WipeId = "";
            [JsonProperty("granted")] public List<string> Granted = new List<string>();
        }

        private class MapUploadMark
        {
            [JsonProperty("map")] public string Map;
        }

        #endregion

        #region Lifecycle

        // hooks that only matter for one category. oxide subscribes every hook
        // method on load, these are dropped in Init and come back in
        // OnServerInitialized for the categories that are on. connect, chat,
        // bans, deaths and damage (god mode under the welcome card) stay on
        private static readonly string[] LootHooks =
        {
            nameof(OnLootEntity), nameof(OnPlayerLootEnd), nameof(OnItemRemovedFromContainer),
            nameof(OnItemDropped), nameof(OnItemPickup)
        };
        private static readonly string[] EntityHooks =
        {
            nameof(OnEntityBuilt), nameof(OnStructureUpgraded), nameof(OnStructureDemolish),
            nameof(OnCupboardDeauthorize), nameof(OnCupboardClearList),
            nameof(OnCodeEntered), nameof(OnCodeChanged), nameof(OnDoorOpened)
        };
        // the loot log needs the trust marks too, so entity or loot
        private static readonly string[] TrustHooks =
        {
            nameof(OnCupboardAuthorize), nameof(OnCupboardAssign),
            nameof(OnTeamAcceptInvite), nameof(OnTeamLeave), nameof(OnTeamKick)
        };
        private static readonly string[] RaidHooks =
        {
            nameof(OnExplosiveThrown), nameof(OnExplosiveDropped), nameof(OnRocketLaunched)
        };
        private static readonly string[] FarmingHooks =
        {
            nameof(OnDispenserGather), nameof(OnDispenserBonus), nameof(OnCollectiblePickup), nameof(OnGrowableGathered)
        };
        private static readonly string[] AdminHooks = { nameof(OnServerCommand) };
        private static readonly string[] AnticheatHooks =
        {
            nameof(OnPlayerViolation), nameof(OnWeaponFired), nameof(OnPlayerAttack)
        };
        // only while the origin list has something on it, see SetOriginItems
        private static readonly string[] OriginHooks =
        {
            nameof(OnItemSplit), nameof(OnItemStacked), nameof(OnItemCraftFinished)
        };

        private bool _itemAddHookOn;
        private bool _killHookOn;
        private bool _unloading;

        private static bool IsSet(string value) => !string.IsNullOrEmpty(value) && value != "REPLACE-ME";

        private void Init()
        {
            _configured = IsSet(_config?.ServerCode) && IsSet(_config?.SharedSecret);
            _processDiffs = ProcessPendingDiffs;
            foreach (var hooks in new[] { LootHooks, EntityHooks, TrustHooks, RaidHooks, FarmingHooks, AdminHooks, AnticheatHooks, OriginHooks })
                SetHooks(hooks, false);
            // these two only while something is tracked, see SetItemAddHook / SetKillHook
            Unsubscribe(nameof(OnItemAddedToContainer));
            Unsubscribe(nameof(OnEntityKill));
        }

        private void SetHooks(string[] hooks, bool on)
        {
            foreach (var hook in hooks)
            {
                if (on) Subscribe(hook);
                else Unsubscribe(hook);
            }
        }

        // OnItemAddedToContainer runs for every item that lands anywhere (ovens,
        // crates refilling, npc loadouts ...). we only need it while a loot
        // panel is open somewhere
        private void SetItemAddHook(bool on)
        {
            if (on == _itemAddHookOn) return;
            _itemAddHookOn = on;
            if (on) Subscribe(nameof(OnItemAddedToContainer));
            else Unsubscribe(nameof(OnItemAddedToContainer));
        }

        // OnEntityKill runs for every entity that despawns (dropped items,
        // corpses, trees, ore ...). it only has work while a damage bucket is open
        private void SetKillHook(bool on)
        {
            if (on == _killHookOn) return;
            _killHookOn = on;
            if (on) Subscribe(nameof(OnEntityKill));
            else Unsubscribe(nameof(OnEntityKill));
        }

        private void OnServerInitialized()
        {
            if (!_configured)
            {
                // the category hooks stay off as well, nothing would send their events
                PrintWarning("server_code and shared_secret are not set. Put the values from the web dashboard into " +
                             "oxide/config/SurvivalAdmins.json, then run: oxide.reload SurvivalAdmins");
                return;
            }

            var cats = _config.Categories;
            SetHooks(LootHooks, cats.Loot);
            SetHooks(EntityHooks, cats.Entity);
            SetHooks(TrustHooks, cats.Entity || cats.Loot);
            SetHooks(RaidHooks, cats.Raid);
            SetHooks(FarmingHooks, cats.Farming);
            SetHooks(AdminHooks, cats.Admin);

            // everyone who has a body right now, saves list walks later
            foreach (var p in BasePlayer.activePlayerList)
                if (p != null) RememberName(p.userID, p.displayName);
            foreach (var p in BasePlayer.sleepingPlayerList)
                if (p != null) RememberName(p.userID, p.displayName);

            Every(_config.FlushIntervalSeconds, () => FlushBuffer(false), nameof(FlushBuffer));
            Every(1f, Housekeeping);

            try
            {
                ServicePointManager.DefaultConnectionLimit = 10;
                ServicePointManager.MaxServicePointIdleTime = 60000;
                var sp = ServicePointManager.FindServicePoint(new Uri(_config.ApiBaseUrl));
                sp.ConnectionLimit = 10;
                sp.MaxIdleTime = 60000;
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not tune ServicePointManager, carrying on: {ex.Message}");
            }

            if (cats.Players && _config.PositionIntervalSeconds > 0)
                Every(_config.PositionIntervalSeconds, BroadcastPlayerPositions);
            if (_config.CommandPollIntervalSeconds > 0)
                Every(_config.CommandPollIntervalSeconds, PollPendingCommands);
            if (cats.Farming)
                Every(30f, FlushFarmingBuffer);

            Every(0.2f, EnforceFreezePositions);

            LoadMutes();
            Every(30f, CleanupExpiredMutes);
            LoadWelcomeSeen();
            LoadDiscordLinked();

            foreach (var p in BasePlayer.activePlayerList)
            {
                if (p != null && !_sessions.ContainsKey(p.UserIDString))
                    _sessions[p.UserIDString] = DateTime.UtcNow;
            }

            SyncAdminList(true);
            Every(15f, () => SyncAdminList(false), nameof(SyncAdminList));
            SyncExistingBans();
            SweepExpiredBans();
            Every(60f, SweepExpiredBans);
            SyncMapInfo();
            ScheduleMapRender();
            CheckWipe();
            LoadKitGranted();

            Puts($"v{Version} initialized. Streaming events to {Url("/ingest")}");
        }

        // oxide destroys our timers on unload by itself
        private void Unload()
        {
            _unloading = true;
            SaveMutes();
            SaveWelcomeSeen();
            SaveDiscordLinked();

            foreach (var player in BasePlayer.activePlayerList)
            {
                if (player == null) continue;
                CuiHelper.DestroyUi(player, CuiWarnBanner);
                CuiHelper.DestroyUi(player, CuiWarnOverlay);
                CuiHelper.DestroyUi(player, CuiWelcomeOverlay);
                CuiHelper.DestroyUi(player, CuiDiscordOverlay);
            }

            FlushAllRaids();
            FlushAllEntityDamage();
            FlushFarmingBuffer();
            FlushBuffer(true);
        }

        // oxide destroys a timer for good once its callback throws. everything
        // recurring goes through here, so one bad tick can't stop raid flushing
        // or the command poll until the next reload
        private Timer Every(float seconds, Action action, string name = null)
        {
            name = name ?? action.Method.Name;
            return timer.Every(seconds, () =>
            {
                try { action(); }
                catch (Exception ex) { WarnOnce("timer " + name, $"{name} failed: {ex}"); }
            });
        }

        #endregion

        #region Helpers

        // update notice: newest version on the website, from the command poll
        private bool _updateAvailable;
        private string _latestPluginVersion;

        // steam id to display name. FindByID / FindSleeping walk the whole player
        // and sleeper list on every call and a lot of events need a name.
        // misses are remembered for 2 min
        private readonly Dictionary<ulong, string> _names = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, float> _nameMisses = new Dictionary<ulong, float>();

        private static bool IsStaff(BasePlayer player)
        {
            return player.IsAdmin || ServerUsers.Is(player.userID, ServerUsers.UserGroup.Moderator);
        }

        private static bool IsRealSteamId(ulong id)
        {
            return id >= 76561197960265728UL && id < 76561202255233023UL;
        }

        private static string Iso(DateTime utc)
        {
            return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        private static JsonPos Pos(Vector3 p)
        {
            return new JsonPos { X = Math.Round(p.x, 2), Y = Math.Round(p.y, 2), Z = Math.Round(p.z, 2) };
        }

        // the weapon as an item (rifle.ak), the prefab if there's no item
        private static string WeaponItem(HitInfo info)
        {
            return info?.Weapon?.GetItem()?.info?.shortname ?? info?.WeaponPrefab?.ShortPrefabName;
        }

        // the other way round, for raids: the prefab that actually hit
        // (explosive.timed.deployed, rocket_basic) tells more than the launcher
        private static string WeaponPrefab(HitInfo info)
        {
            return info?.WeaponPrefab?.ShortPrefabName ?? info?.Weapon?.GetItem()?.info?.shortname;
        }

        // the website version looks like "26.09.24". logs once per new version
        private void CheckForPluginUpdate(string latest)
        {
            if (string.IsNullOrEmpty(latest) || latest == _latestPluginVersion) return;
            _latestPluginVersion = latest;

            var parts = latest.Split('.');
            int major, minor, patch;
            if (parts.Length < 3 || !int.TryParse(parts[0], out major) || !int.TryParse(parts[1], out minor)
                || !int.TryParse(parts[2], out patch))
                return;

            int cmp = major.CompareTo(Version.Major);
            if (cmp == 0) cmp = minor.CompareTo(Version.Minor);
            if (cmp == 0) cmp = patch.CompareTo(Version.Patch);
            _updateAvailable = cmp > 0;
            if (!_updateAvailable) return;

            PrintWarning($"Update available: v{latest} (installed v{Version}). Download it from the SurvivalAdmins dashboard.");
            foreach (var p in BasePlayer.activePlayerList)
                if (p != null && p.IsConnected && IsStaff(p)) SendUpdateNotice(p);
        }

        private static void SendUpdateNotice(BasePlayer player)
        {
            player.ChatMessage("<color=#f97316>[SurvivalAdmins]</color> Your Plugin has an Update! Please install the latest Version for better experience.");
        }

        private string ResolveName(ulong steamId)
        {
            if (steamId == 0) return null;
            string name;
            if (_names.TryGetValue(steamId, out name)) return name;

            float now = UnityEngine.Time.realtimeSinceStartup;
            float missedAt;
            if (_nameMisses.TryGetValue(steamId, out missedAt) && now - missedAt < 120f) return null;

            var p = BasePlayer.FindByID(steamId) ?? BasePlayer.FindSleeping(steamId);
            if (p != null && !string.IsNullOrEmpty(p.displayName))
            {
                RememberName(steamId, p.displayName);
                return p.displayName;
            }
            if (_nameMisses.Count > 5000) _nameMisses.Clear();
            _nameMisses[steamId] = now;
            return null;
        }

        private void RememberName(ulong steamId, string name)
        {
            if (steamId == 0 || string.IsNullOrEmpty(name)) return;
            if (_names.Count > 20000) _names.Clear();
            _names[steamId] = name;
            _nameMisses.Remove(steamId);
        }

        #endregion

        #region Positions

        private bool _positionInFlight;

        private void BroadcastPlayerPositions()
        {
            if (_positionInFlight) return;

            var players = BasePlayer.activePlayerList;
            var positions = new List<PlayerPosition>(players != null ? players.Count : 0);
            if (players != null)
            {
                foreach (var player in players)
                {
                    if (player == null || player.IsNpc) continue;
                    try
                    {
                        var pos = player.transform.position;
                        positions.Add(new PlayerPosition
                        {
                            SteamId = player.UserIDString,
                            Username = player.displayName ?? "",
                            X = Math.Round(pos.x, 1),
                            Y = Math.Round(pos.y, 1),
                            Z = Math.Round(pos.z, 1),
                            Health = Math.Ceiling(player.health),
                            IsSleeping = player.IsSleeping(),
                            IsWounded = player.IsWounded(),
                            TeamId = player.Team != null ? (long)player.Team.teamID : 0L
                        });
                    }
                    catch (Exception ex)
                    {
                        if (UnityEngine.Random.Range(0, 100) == 0)
                            PrintWarning($"Skipping a player position: {ex.Message}");
                    }
                }
            }

            string body = JsonConvert.SerializeObject(new Dictionary<string, object> { { "players", positions } });
            _positionInFlight = true;
            Post("/player-positions", body, 8f, (code, _) =>
            {
                _positionInFlight = false;
                if (code != 0 && (code < 200 || code >= 300))
                    PrintWarning($"Position broadcast failed: HTTP {code}");
            });
        }

        #endregion

        #region Connection + bans

        // steam id string, connected at
        private readonly Dictionary<string, DateTime> _sessions = new Dictionary<string, DateTime>();

        // ServerUsers.Set / Remove fire OnUserBanned / OnUserUnbanned right inside
        // the dashboard ban and unban. those are already recorded on the backend,
        // so ids in here skip the console report
        private readonly HashSet<ulong> _suppressBanReport = new HashSet<ulong>();
        private readonly HashSet<ulong> _suppressUnbanReport = new HashSet<ulong>();

        private void OnPlayerConnected(BasePlayer player)
        {
            if (player == null) return;
            _sessions[player.UserIDString] = DateTime.UtcNow;
            RememberName(player.userID, player.displayName);

            if (_updateAvailable && IsStaff(player))
            {
                timer.Once(8f, () =>
                {
                    if (player != null && player.IsConnected) SendUpdateNotice(player);
                });
            }

            if (IsChatMuted(player.userID))
            {
                // a little later, so it lands after the welcome screen
                timer.Once(2.0f, () =>
                {
                    if (player != null && player.IsConnected) SendMuteNotice(player, "connect");
                });
            }

            // the discord gate (PRO) replaces the welcome screen while it's on.
            // linked players pass straight through and see nothing
            if (GateOn)
            {
                TryShowDiscordGate(player);
            }
            else if (_welcomeConfig != null && _welcomeConfig.Enabled && !_welcomeSeen.Contains(player.userID))
            {
                // first join = until they click the button. wait until the client
                // is out of the loading screen
                var pid = player.userID;
                timer.Once(5.0f, () =>
                {
                    var p = BasePlayer.FindByID(pid);
                    if (p != null && p.IsConnected && _welcomeConfig != null && _welcomeConfig.Enabled
                        && !_welcomeSeen.Contains(pid) && !_welcomeActive.Contains(pid))
                        ShowWelcomeScreen(p, _welcomeConfig, null);
                });
            }

            // no starter kit here: the player still sits on the spawn screen and
            // rust rebuilds the inventory on spawn. see OnPlayerRespawned

            if (!_config.Categories.Connection) return;
            EnqueueEvent("player_connected", "connection", player.UserIDString, player.displayName, null,
                new Dictionary<string, object> { { "ip", player.net?.connection?.ipaddress ?? "" } });
        }

        // first real spawn, and every death respawn (those are no-ops through
        // _kitGranted)
        private void OnPlayerRespawned(BasePlayer player) => ScheduleStarterKit(player);

        // reconnect of a live body: it wakes up instead of respawning
        private void OnPlayerSleepEnded(BasePlayer player) => ScheduleStarterKit(player);

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            EndLoot(player.userID);
            CleanupPlayerWarning(player.userID);
            // not acknowledged / not linked: shows again on the next join
            CleanupWelcome(player.userID);
            CleanupDiscordGate(player.userID);
            _kitScheduled.Remove(player.userID);

            double sessionMinutes = 0;
            DateTime connectedAt;
            if (_sessions.TryGetValue(player.UserIDString, out connectedAt))
            {
                sessionMinutes = Math.Round((DateTime.UtcNow - connectedAt).TotalMinutes, 1);
                _sessions.Remove(player.UserIDString);
            }

            if (!_config.Categories.Connection) return;
            EnqueueEvent("player_disconnected", "connection", player.UserIDString, player.displayName, null,
                new Dictionary<string, object>
                {
                    { "reason", reason ?? "" },
                    { "session_minutes", sessionMinutes }
                });
        }

        private void OnUserKicked(IPlayer player, string reason)
        {
            if (!_config.Categories.Connection || player == null) return;
            EnqueueEvent("player_kicked", "connection", player.Id, player.Name, null,
                new Dictionary<string, object> { { "reason", reason ?? "" } });
        }

        private void OnUserBanned(string name, string id, string address, string reason)
        {
            ulong steamId;
            bool parsed = ulong.TryParse(id, out steamId);

            if (_config.Categories.Connection)
            {
                EnqueueEvent("player_banned", "connection", id, name, null,
                    new Dictionary<string, object> { { "address", address ?? "" }, { "reason", reason ?? "" } });
            }

            if (parsed && _suppressBanReport.Contains(steamId)) return;

            // console ban (ban / banid): report it so it shows in the ban list
            ReportBans(new List<object>
            {
                new Dictionary<string, object>
                {
                    { "steam_id", id ?? "" },
                    { "username", name ?? "" },
                    { "reason", string.IsNullOrEmpty(reason) ? "Banned via server console" : reason }
                }
            }, "console ban", id);
        }

        // also fires for "unban" typed in the server console, which the backend
        // would never hear about otherwise. without this report the ip_bans row
        // stays and protection.ts bans the player again on his next connect
        private void OnUserUnbanned(string name, string id, string ipAddress)
        {
            ulong steamId;
            bool parsed = ulong.TryParse(id, out steamId);

            if (_config.Categories.Connection)
            {
                EnqueueEvent("player_unbanned", "connection", id, name, null,
                    new Dictionary<string, object> { { "address", ipAddress ?? "" } });
            }

            if (parsed && _suppressUnbanReport.Contains(steamId)) return;

            string payload = JsonConvert.SerializeObject(new Dictionary<string, object>
            {
                { "steam_id", id ?? "" },
                { "username", name ?? "" },
                { "reason", "Unbanned via server console" }
            });
            Post("/unban-report", payload, 5f, (code, _) =>
            {
                if (code >= 200 && code < 300) Puts($"Reported console unban for {id}");
                else PrintWarning($"Unban report for {id} failed: HTTP {code}");
            });
        }

        // the backend only inserts what it doesn't know yet, so the startup
        // backfill and single console bans use the same call
        private void ReportBans(List<object> bans, string label, string logId)
        {
            if (bans == null || bans.Count == 0) return;
            string payload = JsonConvert.SerializeObject(new Dictionary<string, object> { { "bans", bans } });
            Post("/ban-sync", payload, 15f, (code, _) =>
            {
                if (code >= 200 && code < 300)
                    Puts($"Reported {label} for {logId} ({bans.Count} entr{(bans.Count == 1 ? "y" : "ies")})");
                else
                    PrintWarning($"Ban sync for {logId} failed: HTTP {code}");
            });
        }

        // on load: push the server's own ban list (users.cfg) once, so console
        // bans and bans from before SA show up in the dashboard. everything goes
        // over as permanent, ended time bans are left out (the sweep removes them)
        private void SyncExistingBans()
        {
            try
            {
                var bans = new List<object>();
                foreach (var u in ServerUsers.GetAll(ServerUsers.UserGroup.Banned))
                {
                    if (u == null || u.IsExpired) continue;
                    bans.Add(new Dictionary<string, object>
                    {
                        { "steam_id", u.steamid.ToString() },
                        { "username", u.username ?? "" },
                        { "reason", string.IsNullOrEmpty(u.notes) ? "Banned (imported from server)" : u.notes }
                    });
                }

                if (bans.Count == 0)
                {
                    Puts("Ban backfill: no bans on the server.");
                    return;
                }
                ReportBans(bans, "ban backfill", $"{bans.Count} bans");
            }
            catch (Exception ex)
            {
                PrintWarning($"Ban backfill failed: {ex.Message}");
            }
        }

        #endregion

        #region Chat

        private void LogChat(BasePlayer player, string message, ConVar.Chat.ChatChannel channel, bool blocked = false)
        {
            if (!_config.Categories.Chat) return;
            var data = new Dictionary<string, object>
            {
                { "channel", channel.ToString() },
                { "message", message }
            };
            if (blocked) data["blocked_reason"] = "muted";
            EnqueueEvent(blocked ? "chat_message_blocked" : "chat_message", "chat",
                player.UserIDString, player.displayName, null, data);
        }

        private object OnPlayerChat(BasePlayer player, string message, ConVar.Chat.ChatChannel channel)
        {
            if (player == null || string.IsNullOrEmpty(message)) return null;

            // team chat is never muted
            if (channel == ConVar.Chat.ChatChannel.Team)
            {
                LogChat(player, message, channel);
                return null;
            }

            if (IsChatMuted(player.userID))
            {
                SendMuteNotice(player, "send_blocked");
                LogChat(player, message, channel, true);
                return true;
            }

            // only global chat is resent by hand below. clan, cards and local chat
            // keep rust's own delivery, otherwise they would reach everyone
            if (_activeMutes.Count == 0 || channel != ConVar.Chat.ChatChannel.Global)
            {
                LogChat(player, message, channel);
                return null;
            }

            // someone is muted: cancel the broadcast and send it to everyone
            // except the muted listeners ourselves
            try
            {
                var senderId = player.userID;
                var senderName = player.displayName ?? "";
                var color = player.IsAdmin ? "#aaff55" : "#5af";
                foreach (var listener in BasePlayer.activePlayerList)
                {
                    if (listener == null || !listener.IsConnected) continue;
                    if (listener.userID != senderId && IsChatMuted(listener.userID)) continue;
                    // chat.add2 = channel, sender id, text, name, name color. the
                    // client shows name and avatar like a normal message (the old
                    // chat.add has no name, so both went missing)
                    listener.SendConsoleCommand("chat.add2", (int)channel, player.UserIDString, message, senderName, color);
                }
                // keep rust's own console line
                Puts($"[CHAT] {senderName} ({senderId}): {message}");
            }
            catch (Exception ex)
            {
                // better the original message than nobody hearing anything
                PrintWarning($"Resending chat by hand failed: {ex.Message}");
                LogChat(player, message, channel);
                return null;
            }

            LogChat(player, message, channel);
            return true;
        }

        #endregion

        #region Combat

        private void OnEntityDeath(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null) return;

            var victim = entity as BasePlayer;
            if (victim != null)
            {
                EndLoot(victim.userID);
                if (!_config.Categories.Combat) return;

                var attacker = info?.InitiatorPlayer;
                var data = new Dictionary<string, object>
                {
                    { "victim_name", victim.displayName ?? "" },
                    { "attacker_name", attacker?.displayName ?? "" },
                    { "weapon", WeaponItem(info) ?? "" },
                    { "bodypart", info?.boneArea.ToString() ?? "" },
                    { "headshot", info?.isHeadshot ?? false },
                    { "distance", info != null ? Vector3.Distance(info.PointStart, info.PointEnd) : 0.0f },
                    { "position", Pos(victim.transform.position) }
                };
                if (attacker == null)
                {
                    try { AddDeathCause(victim, info, data); }
                    catch (Exception ex) { PrintWarning($"Cause of death lookup failed: {ex.Message}"); }
                }
                EnqueueEvent(attacker != null ? "player_kill" : "player_death", "combat",
                    attacker?.UserIDString, attacker?.displayName, victim.UserIDString, data);
                return;
            }

            if (_config.Categories.Loot)
            {
                // the raid part below has to run even if this one fails
                try { OnStorageDeath(entity, info); }
                catch (Exception ex) { PrintWarning($"Logging a destroyed box failed: {ex.Message}"); }
            }

            if (!_config.Categories.Raid || !IsStructuralTarget(entity)) return;

            var raider = info?.InitiatorPlayer;
            if (raider == null)
            {
                // parts that fall down after the wall under them was blown
                TryAttributeCollapse(entity);
                return;
            }
            if (!IsSelfOrTeammate(raider, entity)) MarkBuildingRaided(entity, raider);
            RecordRaidDamage(raider, entity, info, destroyed: true);
            RecordEntityDamage(raider, entity, info, destroyed: true);
            // entity_destroyed went out in RecordEntityDamage, the bucket can go
            DropEntityBucket(EntityKey(raider, entity));
        }

        // runs for every bit of damage on the server, bleeding and hunger
        // included, so the way out for "not ours" has to stay short
        private object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null) return null;

            // god mode while the welcome screen or the discord gate is up,
            // whatever the raid category says
            if (_welcomeActive.Count > 0 || _discordGateActive.Count > 0)
            {
                var held = entity as BasePlayer;
                if (held != null && (_welcomeActive.Contains(held.userID) || _discordGateActive.Contains(held.userID)))
                    return true;
            }

            if (info == null || !_config.Categories.Raid || !IsStructuralTarget(entity)) return null;
            var attacker = info.InitiatorPlayer;
            if (attacker == null) return null; // decay, npcs

            // the base bucket (raid_damage) only takes explosives and fire, a few
            // bullets would just be noise there. the per entity bucket takes all
            if (IsExplosiveDamage(info))
            {
                if (!IsSelfOrTeammate(attacker, entity)) MarkBuildingRaided(entity, attacker);
                RecordRaidDamage(attacker, entity, info, destroyed: false);
            }
            RecordEntityDamage(attacker, entity, info, destroyed: false);
            return null;
        }

        // some entities only fire OnEntityKill, some fire both. MarkDestroyed
        // makes sure only one entity_destroyed goes out per net id.
        // only subscribed while there are damage buckets
        private void OnEntityKill(BaseNetworkable networkable)
        {
            if (_entityDamage.Count == 0) return;
            var entity = networkable as BaseCombatEntity;
            if (entity == null || entity.net == null || !IsStructuralTarget(entity)) return;

            EntityDamageState recent;
            if (!_lastHitOn.TryGetValue(entity.net.ID.Value, out recent)) return;
            if (MarkDestroyed(recent.EntityNetId))
            {
                EmitEntity(recent, true);
                DropEntityBucket(recent.Key);
            }
        }

        // autosave every few minutes: a good moment to push open raid buckets out
        private void OnServerSave()
        {
            if (_raids.Count == 0 && _entityDamage.Count == 0) return;
            FlushAllRaids();
            FlushAllEntityDamage();
        }

        private void OnServerShutdown()
        {
            FlushAllRaids();
            FlushAllEntityDamage();
            FlushBuffer(true);
        }

        #endregion

        #region Loot + building

        // Loot is tracked live. OnLootEntity registers the item containers of the
        // looted entity. every item that enters or leaves one of them (or the
        // looter's own inventory) marks the box dirty, and on the next tick the
        // box is counted again and compared with what it held before. the
        // difference is what that player took or put in.
        //
        // containers a player built, and the loot bag a destroyed one drops, log
        // box_opened / box_taken / box_deposited / box_destroyed under the
        // entity's net id, so the dashboard can rebuild a box's history. world
        // loot (crates, barrels, corpses, backpacks) logs loot_opened / item_taken.

        private class Looter
        {
            public string Name;
            public Dictionary<string, int> Inventory;   // machines only
        }

        private class TrackedBox
        {
            public BaseEntity Entity;
            public ulong Id;            // net id of the looted entity
            public ulong LogId;         // id the events are filed under (the origin box for a loot bag)
            public string Prefab;
            public string Kind;         // storage / corpse / backpack / drop
            public ulong OwnerId;
            public string OwnerName;
            public Vector3 Position;
            public bool PlayerOwned;
            public bool Machine;        // oven, recycler, mixing table ...
            public ulong CorpseOf;      // corpse / backpack: whose it was
            public readonly List<ItemContainer> Containers = new List<ItemContainer>();
            public Dictionary<string, int> Baseline = new Dictionary<string, int>();
            public readonly Dictionary<ulong, Looter> Looters = new Dictionary<ulong, Looter>();
            // item ids of single items that moved in / out since the last diff
            public readonly Dictionary<string, List<ulong>> UidsIn = new Dictionary<string, List<ulong>>();
            public readonly Dictionary<string, List<ulong>> UidsOut = new Dictionary<string, List<ulong>>();
            // stacks on the origin list: item id and amount, only to tag the
            // event. the amount itself still comes from counting
            public readonly Dictionary<string, Dictionary<ulong, int>> StackIn = new Dictionary<string, Dictionary<ulong, int>>();
            public readonly Dictionary<string, Dictionary<ulong, int>> StackOut = new Dictionary<string, Dictionary<ulong, int>>();
            // item keys that moved since the last diff, per actor (0 = not known yet)
            public readonly Dictionary<ulong, HashSet<string>> Dirty = new Dictionary<ulong, HashSet<string>>();
        }

        // who last took a single item out of their inventory, so a drop right
        // after can be put on them
        private class RecentRemoval
        {
            public ulong Player;
            public string Name;
            public DateTime At;
        }

        private class DropOrigin
        {
            public ulong BoxId;
            public string Prefab;
            public ulong OwnerId;
            public string OwnerName;
            public DateTime At;
        }

        private readonly Dictionary<ulong, TrackedBox> _boxes = new Dictionary<ulong, TrackedBox>();          // entity net id
        private readonly Dictionary<ulong, TrackedBox> _boxByContainer = new Dictionary<ulong, TrackedBox>(); // ItemContainer uid
        private readonly Dictionary<ulong, ulong> _lootingBox = new Dictionary<ulong, ulong>();               // player, entity net id
        private readonly List<TrackedBox> _dirtyBoxes = new List<TrackedBox>();
        private readonly List<TrackedBox> _diffWork = new List<TrackedBox>();
        private bool _diffScheduled;
        private Action _processDiffs;
        private readonly Dictionary<ulong, DropOrigin> _dropOrigins = new Dictionary<ulong, DropOrigin>();    // loot bag net id
        private readonly Dictionary<ulong, RecentRemoval> _recentRemovals = new Dictionary<ulong, RecentRemoval>(); // item uid

        // shortname. blueprints get ".blueprint" behind the item they unlock,
        // built once per item id
        private static readonly Dictionary<int, string> BlueprintKeys = new Dictionary<int, string>();

        private static string ItemKey(Item item)
        {
            if (item == null || item.info == null) return null;
            int bp = item.blueprintTarget;
            if (bp != 0)
            {
                string key;
                if (BlueprintKeys.TryGetValue(bp, out key)) return key ?? item.info.shortname;
                var target = ItemManager.FindItemDefinition(bp);
                key = target != null ? target.shortname + ".blueprint" : null;
                BlueprintKeys[bp] = key;
                if (key != null) return key;
            }
            return item.info.shortname;
        }

        private static Dictionary<string, int> CountItems(List<ItemContainer> containers)
        {
            var counts = new Dictionary<string, int>();
            foreach (var c in containers)
            {
                if (c == null || c.itemList == null) continue;
                foreach (var item in c.itemList)
                {
                    var key = ItemKey(item);
                    if (key == null) continue;
                    int have;
                    counts.TryGetValue(key, out have);
                    counts[key] = have + item.amount;
                }
            }
            return counts;
        }

        private static Dictionary<string, int> CountPlayerItems(BasePlayer player)
        {
            if (player == null || player.inventory == null) return new Dictionary<string, int>();
            return CountItems(new List<ItemContainer>
            {
                player.inventory.containerMain,
                player.inventory.containerBelt,
                player.inventory.containerWear
            });
        }

        private static void CollectContainers(BaseEntity entity, List<ItemContainer> list)
        {
            var storage = entity as StorageContainer;
            if (storage != null && storage.inventory != null) list.Add(storage.inventory);

            var corpse = entity as LootableCorpse;
            if (corpse != null && corpse.containers != null)
                foreach (var c in corpse.containers)
                    if (c != null) list.Add(c);

            var drop = entity as DroppedItemContainer;
            if (drop != null && drop.inventory != null) list.Add(drop.inventory);
        }

        // machines change their own contents (smelting, recycling, mixing,
        // research), so only the player's side of a move counts there
        private static readonly string[] MachinePrefabParts =
        {
            "mixingtable", "researchtable", "composter", "repairbench", "workbench",
            "planter", "trough", "generator", "fuel"
        };

        private static bool IsMachine(BaseEntity entity)
        {
            if (entity is BaseOven || entity is Recycler) return true;
            var prefab = entity.ShortPrefabName ?? "";
            foreach (var part in MachinePrefabParts)
                if (prefab.Contains(part)) return true;
            return false;
        }

        private TrackedBox CreateBox(BaseEntity entity, ulong netId)
        {
            var box = new TrackedBox
            {
                Entity = entity,
                Id = netId,
                LogId = netId,
                Prefab = entity.ShortPrefabName ?? "",
                Kind = "storage",
                OwnerId = entity.OwnerID,
                Position = entity.transform.position,
                Machine = IsMachine(entity)
            };

            // corpses and backpacks of killed players are ordinary pvp loot and
            // stay in the normal loot log
            var corpse = entity as LootableCorpse;
            if (corpse != null)
            {
                box.Kind = "corpse";
                if (IsRealSteamId(corpse.playerSteamID)) box.CorpseOf = corpse.playerSteamID;
            }

            var drop = entity as DroppedItemContainer;
            if (drop != null)
            {
                DropOrigin origin;
                if (_dropOrigins.TryGetValue(netId, out origin))
                {
                    // the bag a destroyed box dropped: filed under that box
                    box.Kind = "drop";
                    box.LogId = origin.BoxId;
                    box.Prefab = origin.Prefab;
                    box.OwnerId = origin.OwnerId;
                    box.OwnerName = origin.OwnerName;
                }
                else
                {
                    box.Kind = "backpack";
                    if (IsRealSteamId(drop.playerSteamID)) box.CorpseOf = drop.playerSteamID;
                }
            }

            box.PlayerOwned = (box.Kind == "storage" || box.Kind == "drop") && IsRealSteamId(box.OwnerId);
            if (box.OwnerName == null && box.PlayerOwned) box.OwnerName = ResolveName(box.OwnerId);
            CollectContainers(entity, box.Containers);
            return box;
        }

        private void RegisterBox(TrackedBox box)
        {
            _boxes[box.Id] = box;
            foreach (var c in box.Containers)
                if (c != null) _boxByContainer[c.uid.Value] = box;
            SetItemAddHook(true);
        }

        // Housekeeping switches the add hook off again once nothing is open
        private void ReleaseBox(TrackedBox box)
        {
            _boxes.Remove(box.Id);
            foreach (var c in box.Containers)
                if (c != null) _boxByContainer.Remove(c.uid.Value);
            foreach (var pid in box.Looters.Keys)
                _lootingBox.Remove(pid);
            box.Looters.Clear();
            if (box.Dirty.Count > 0)
            {
                box.Dirty.Clear();
                _dirtyBoxes.Remove(box);
            }
        }

        // owner / team / authed (tool cupboard) / foreign, "world" for loot
        // nobody built
        private static string Relation(BasePlayer player, ulong ownerId, BaseEntity entity)
        {
            if (player == null) return "unknown";
            if (!IsRealSteamId(ownerId)) return "world";
            if (ownerId == player.userID) return "owner";
            if (IsSelfOrTeammate(player, ownerId)) return "team";
            try
            {
                var priv = entity != null && !entity.IsDestroyed ? entity.GetBuildingPrivilege() : null;
                if (priv != null && priv.IsAuthed(player)) return "authed";
            }
            catch { }
            return "foreign";
        }

        private Dictionary<string, object> BoxData(TrackedBox box)
        {
            var data = new Dictionary<string, object>
            {
                { "container", box.Prefab },
                { "container_id", box.LogId.ToString() },
                { "kind", box.Kind },
                { "owner_id", box.OwnerId != 0 ? box.OwnerId.ToString() : null },
                { "owner_name", box.OwnerName },
                { "position", Pos(box.Position) }
            };
            if (box.Kind == "drop")
                data["drop_id"] = box.Id.ToString();
            if (box.CorpseOf != 0)
            {
                data["corpse_of"] = box.CorpseOf.ToString();
                data["corpse_name"] = ResolveName(box.CorpseOf);
            }
            return data;
        }

        private void OnLootEntity(BasePlayer player, BaseEntity entity)
        {
            if (!_config.Categories.Loot || player == null || entity == null) return;

            ulong pid = player.userID;
            EndLoot(pid);
            if (entity.net == null) return;
            ulong netId = entity.net.ID.Value;

            TrackedBox box;
            if (_boxes.TryGetValue(netId, out box))
            {
                // someone else has it open already: settle their moves first
                FlushBoxDiffs(box);
            }
            else
            {
                box = CreateBox(entity, netId);
                box.Baseline = CountItems(box.Containers);
                RegisterBox(box);
            }

            box.Looters[pid] = new Looter
            {
                Name = player.displayName ?? "",
                Inventory = box.Machine ? CountPlayerItems(player) : null
            };
            _lootingBox[pid] = netId;

            var data = BoxData(box);
            if (box.PlayerOwned)
            {
                data["relation"] = TrustRelation(player, box.OwnerId, entity, data);
                data["contents"] = new Dictionary<string, int>(box.Baseline);
                EnqueueEvent("box_opened", "loot", player.UserIDString, player.displayName, box.OwnerId.ToString(), data);
            }
            else
            {
                data.Remove("kind");
                data.Remove("container_id");
                EnqueueEvent("loot_opened", "loot", player.UserIDString, player.displayName, null, data);
            }

            // some entities hand the player extra containers we don't know by
            // type. pick those up once the loot panel is filled
            NextTick(() => AdoptLootContainers(player, box));
        }

        private void AdoptLootContainers(BasePlayer player, TrackedBox box)
        {
            if (player == null || player.inventory == null || player.inventory.loot == null) return;
            if (!_boxes.ContainsKey(box.Id) || !box.Looters.ContainsKey(player.userID)) return;
            var looted = player.inventory.loot.containers;
            if (looted == null) return;
            foreach (var c in looted)
            {
                if (c == null || box.Containers.Contains(c) || _boxByContainer.ContainsKey(c.uid.Value)) continue;
                box.Containers.Add(c);
                _boxByContainer[c.uid.Value] = box;
                foreach (var kv in CountItems(new List<ItemContainer> { c }))
                {
                    int have;
                    box.Baseline.TryGetValue(kv.Key, out have);
                    box.Baseline[kv.Key] = have + kv.Value;
                }
            }
        }

        private void OnPlayerLootEnd(PlayerLoot loot)
        {
            if (loot == null) return;
            var player = loot.GetComponent<BasePlayer>();
            if (player != null) EndLoot(player.userID);
        }

        private void EndLoot(ulong pid)
        {
            ulong netId;
            if (!_lootingBox.TryGetValue(pid, out netId)) return;
            _lootingBox.Remove(pid);
            TrackedBox box;
            if (!_boxes.TryGetValue(netId, out box)) return;
            try
            {
                FlushBoxDiffs(box);
                // safety net: anything that moved without a hook while this
                // player was alone at a normal box
                if (!box.Machine && box.Looters.Count == 1 && box.Looters.ContainsKey(pid))
                    DiffBox(box, pid, null);
            }
            catch (Exception ex)
            {
                PrintWarning($"Finishing a loot session failed: {ex.Message}");
            }
            box.Looters.Remove(pid);
            if (box.Looters.Count == 0) ReleaseBox(box);
        }

        private void OnItemAddedToContainer(ItemContainer container, Item item) => TrackItemMove(container, item, true);

        private void OnItemRemovedFromContainer(ItemContainer container, Item item) => TrackItemMove(container, item, false);

        // weapons, armour, tools ... everything that doesn't stack keeps its
        // item id for its whole life and can be followed from hand to hand
        private static bool IsSingle(Item item)
        {
            return item != null && item.info != null && item.info.stackable <= 1;
        }

        private static List<string> UidStrings(List<ulong> uids)
        {
            var list = new List<string>(uids.Count);
            foreach (var u in uids) list.Add(u.ToString());
            return list;
        }

        private static List<ulong> TakeUids(Dictionary<string, List<ulong>> map, string key)
        {
            List<ulong> list;
            if (!map.TryGetValue(key, out list)) return null;
            map.Remove(key);
            return list.Count > 0 ? list : null;
        }

        // runs for every item move on the server, keep the common case cheap
        private void TrackItemMove(ItemContainer container, Item item, bool added)
        {
            if (container == null || item == null) return;
            if (added && _pendingSplit != null) MatchSplit(item, container);
            var owner = container.playerOwner;
            // npcs drop their gear on death too, only real players matter
            if (!added && owner != null && IsTracked(item) && IsRealSteamId(owner.userID))
                RememberPlayerRemoval(owner, item);
            if (_boxes.Count == 0) return;

            TrackedBox box;
            if (_boxByContainer.TryGetValue(container.uid.Value, out box))
            {
                if (box.Machine) return;
                var key = ItemKey(item);
                if (key == null) return;
                if (IsSingle(item))
                {
                    var map = added ? box.UidsIn : box.UidsOut;
                    List<ulong> list;
                    if (!map.TryGetValue(key, out list)) map[key] = list = new List<ulong>();
                    list.Add(item.uid.Value);
                }
                else if (IsOriginItem(item))
                {
                    NoteStack(added ? box.StackIn : box.StackOut, key, item.uid.Value, item.amount);
                }
                // with one looter it's his. with several, the player side of
                // the move tells us who (actor 0 = settle later)
                ulong only = 0;
                if (box.Looters.Count == 1)
                    foreach (var k in box.Looters.Keys) only = k;
                MarkDirty(box, only, key);
                return;
            }

            if (owner == null) return;
            ulong netId;
            if (_lootingBox.TryGetValue(owner.userID, out netId) && _boxes.TryGetValue(netId, out box))
                MarkDirty(box, owner.userID, ItemKey(item));
        }

        private void MarkDirty(TrackedBox box, ulong actor, string key)
        {
            if (key == null) return;
            if (box.Machine && actor == 0) return;
            HashSet<string> keys;
            if (!box.Dirty.TryGetValue(actor, out keys))
            {
                keys = new HashSet<string>();
                box.Dirty[actor] = keys;
                if (box.Dirty.Count == 1) _dirtyBoxes.Add(box);
            }
            keys.Add(key);
            if (!_diffScheduled)
            {
                _diffScheduled = true;
                NextTick(_processDiffs);
            }
        }

        private void ProcessPendingDiffs()
        {
            _diffScheduled = false;
            if (_dirtyBoxes.Count == 0) return;
            _diffWork.Clear();
            _diffWork.AddRange(_dirtyBoxes);
            _dirtyBoxes.Clear();
            foreach (var box in _diffWork) RunDiffs(box);
            _diffWork.Clear();
        }

        private void FlushBoxDiffs(TrackedBox box)
        {
            if (box.Dirty.Count == 0) return;
            _dirtyBoxes.Remove(box);
            RunDiffs(box);
        }

        // named players first, the unattributed rest afterwards: by then the
        // player side has usually settled the same item already
        private void RunDiffs(TrackedBox box)
        {
            if (box.Dirty.Count == 0) return;
            var work = new List<KeyValuePair<ulong, HashSet<string>>>(box.Dirty);
            box.Dirty.Clear();
            if (!_boxes.ContainsKey(box.Id)) return;
            if (work.Count > 1)
                work.Sort((a, b) => (a.Key == 0 ? 1 : 0).CompareTo(b.Key == 0 ? 1 : 0));
            foreach (var p in work)
            {
                // one bad diff must not swallow the others
                try
                {
                    if (box.Machine) DiffMachine(box, p.Key, p.Value);
                    else DiffBox(box, p.Key, p.Value);
                }
                catch (Exception ex)
                {
                    PrintWarning($"Loot diff failed: {ex.Message}");
                }
            }
        }

        private void DiffBox(TrackedBox box, ulong actor, HashSet<string> keys)
        {
            if (box.Entity == null || box.Entity.IsDestroyed) return;
            var now = CountItems(box.Containers);

            bool ambiguous = false;
            if (actor == 0)
            {
                foreach (var k in box.Looters.Keys) { actor = k; break; }
                ambiguous = box.Looters.Count > 1;
            }

            var check = keys != null ? new HashSet<string>(keys) : new HashSet<string>(now.Keys.Union(box.Baseline.Keys));
            foreach (var k in box.UidsIn.Keys) check.Add(k);
            foreach (var k in box.UidsOut.Keys) check.Add(k);
            foreach (var key in check)
            {
                int before, after;
                box.Baseline.TryGetValue(key, out before);
                now.TryGetValue(key, out after);
                if (after > 0) box.Baseline[key] = after; else box.Baseline.Remove(key);

                // single items: the ids say exactly what went where. an id that
                // left and came back in the same tick only changed its slot
                var outU = TakeUids(box.UidsOut, key);
                var inU = TakeUids(box.UidsIn, key);
                if (outU != null && inU != null)
                {
                    var both = new HashSet<ulong>(outU.Intersect(inU));
                    outU.RemoveAll(both.Contains);
                    inU.RemoveAll(both.Contains);
                    if (outU.Count == 0) outU = null;
                    if (inU.Count == 0) inU = null;
                }
                var sOut = TakeStack(box.StackOut, key);
                var sIn = TakeStack(box.StackIn, key);
                if (actor == 0) continue;
                if (outU != null || inU != null)
                {
                    if (outU != null) EmitBoxChange(box, actor, key, -outU.Count, ambiguous, outU);
                    if (inU != null) EmitBoxChange(box, actor, key, inU.Count, ambiguous, inU);
                    continue;
                }
                if (after != before)
                    EmitBoxChange(box, actor, key, after - before, ambiguous, StackUids(after < before ? sOut : sIn, after < before ? sIn : sOut), true);
            }
        }

        // machines: the player's inventory is the truth for the amount, the
        // machine only confirms the direction. crafting that finishes while the
        // panel is open grows the inventory but not from the machine, ignored
        private void DiffMachine(TrackedBox box, ulong actor, HashSet<string> keys)
        {
            Looter looter;
            if (actor == 0 || !box.Looters.TryGetValue(actor, out looter) || looter.Inventory == null) return;
            var player = BasePlayer.FindByID(actor);
            if (player == null) return;
            var inv = CountPlayerItems(player);
            var now = box.Entity != null && !box.Entity.IsDestroyed ? CountItems(box.Containers) : new Dictionary<string, int>();

            foreach (var key in keys)
            {
                int invBefore, invAfter, boxBefore, boxAfter;
                looter.Inventory.TryGetValue(key, out invBefore);
                inv.TryGetValue(key, out invAfter);
                box.Baseline.TryGetValue(key, out boxBefore);
                now.TryGetValue(key, out boxAfter);
                looter.Inventory[key] = invAfter;
                if (boxAfter > 0) box.Baseline[key] = boxAfter; else box.Baseline.Remove(key);

                int gained = invAfter - invBefore;
                int boxDelta = boxAfter - boxBefore;
                if ((gained > 0 && boxDelta < 0) || (gained < 0 && boxDelta > 0))
                    EmitBoxChange(box, actor, key, -gained, false, null);
            }
        }

        private void EmitBoxChange(TrackedBox box, ulong actor, string key, int delta, bool ambiguous, List<ulong> uids, bool stack = false)
        {
            if (delta == 0) return;
            Looter looter;
            string name = box.Looters.TryGetValue(actor, out looter) ? looter.Name : ResolveName(actor);
            string actorId = actor.ToString();

            var data = BoxData(box);
            data["item"] = key;
            data["amount"] = Math.Abs(delta);
            if (ambiguous) data["ambiguous"] = true;
            if (uids != null && uids.Count > 0)
            {
                data["uids"] = UidStrings(uids);
                if (stack) data["stack"] = true;
            }

            if (box.PlayerOwned)
            {
                var player = BasePlayer.FindByID(actor);
                data["relation"] = player != null ? TrustRelation(player, box.OwnerId, box.Entity, data) : "unknown";
                EnqueueEvent(delta < 0 ? "box_taken" : "box_deposited", "loot", actorId, name, box.OwnerId.ToString(), data);
            }
            else if (delta < 0)
            {
                // world loot: only what was taken
                data.Remove("kind");
                data.Remove("container_id");
                EnqueueEvent("item_taken", "loot", actorId, name, null, data);
            }
        }

        // a player built storage dies: log what was inside and who did it, then
        // watch for the loot bag the contents fall into
        private void OnStorageDeath(BaseCombatEntity entity, HitInfo info)
        {
            var storage = entity as StorageContainer;
            if (storage == null || storage.inventory == null || entity.net == null) return;
            ulong owner = entity.OwnerID;
            if (!IsRealSteamId(owner)) return;
            ulong netId = entity.net.ID.Value;

            TrackedBox tracked;
            if (_boxes.TryGetValue(netId, out tracked))
            {
                FlushBoxDiffs(tracked);
                ReleaseBox(tracked);
            }

            var pos = entity.transform.position;
            var contents = CountItems(new List<ItemContainer> { storage.inventory });
            var attacker = info?.InitiatorPlayer;
            string ownerName = ResolveName(owner);
            string prefab = entity.ShortPrefabName ?? "";

            var data = new Dictionary<string, object>
            {
                { "container", prefab },
                { "container_id", netId.ToString() },
                { "kind", "storage" },
                { "owner_id", owner.ToString() },
                { "owner_name", ownerName },
                { "position", Pos(pos) },
                { "contents", contents },
                { "weapon", WeaponItem(info) ?? "" }
            };
            var deathUids = new List<string>();
            foreach (var it in storage.inventory.itemList)
                if (IsSingle(it)) deathUids.Add(it.uid.Value.ToString());
            if (deathUids.Count > 0) data["uids"] = deathUids;
            if (attacker != null)
            {
                data["attacker_name"] = attacker.displayName ?? "";
                data["relation"] = TrustRelation(attacker, owner, entity, data);
            }
            else
            {
                data["relation"] = "unknown";
            }
            EnqueueEvent("box_destroyed", "loot", attacker?.UserIDString, attacker?.displayName, owner.ToString(), data);

            if (contents.Count == 0) return;

            // the bag spawns while the box dies. remember what was lying around
            // before, a moment later the new bag is ours
            var before = new HashSet<ulong>();
            foreach (var d in NearbyDrops(pos)) before.Add(d.net.ID.Value);
            var origin = new DropOrigin
            {
                BoxId = netId,
                Prefab = prefab,
                OwnerId = owner,
                OwnerName = ownerName,
                At = DateTime.UtcNow
            };
            timer.Once(1f, () =>
            {
                foreach (var d in NearbyDrops(pos))
                {
                    ulong id = d.net.ID.Value;
                    if (!before.Contains(id) && !_dropOrigins.ContainsKey(id)) _dropOrigins[id] = origin;
                }
                PruneDropOrigins();
            });
        }

        private static List<DroppedItemContainer> NearbyDrops(Vector3 pos)
        {
            var found = new List<DroppedItemContainer>();
            Vis.Entities(pos, 4f, found);
            found.RemoveAll(d => d == null || d.net == null || d.IsDestroyed);
            return found;
        }

        private void PruneDropOrigins()
        {
            if (_dropOrigins.Count < 200) return;
            var cutoff = DateTime.UtcNow.AddHours(-3);
            foreach (var k in _dropOrigins.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                _dropOrigins.Remove(k);
        }

        // the dashboard wants to look into a box right now
        private void InspectContainer(PendingCommand cmd)
        {
            var data = new Dictionary<string, object>
            {
                { "command_id", cmd.Id },
                { "container_id", cmd.Target ?? "" }
            };
            string targetId = null;

            ulong id;
            BaseEntity entity = null;
            if (ulong.TryParse(cmd.Target, out id) && id != 0)
                entity = BaseNetworkable.serverEntities.Find(new NetworkableId(id)) as BaseEntity;

            if (entity == null || entity.IsDestroyed)
            {
                data["found"] = false;
            }
            else
            {
                var containers = new List<ItemContainer>();
                CollectContainers(entity, containers);
                ulong owner = entity.OwnerID;
                data["found"] = true;
                data["container"] = entity.ShortPrefabName ?? "";
                data["owner_id"] = owner != 0 ? owner.ToString() : null;
                data["owner_name"] = ResolveName(owner);
                data["position"] = Pos(entity.transform.position);
                data["contents"] = CountItems(containers);

                int capacity = 0;
                int offset = 0;
                var slots = new List<Dictionary<string, object>>();
                foreach (var c in containers)
                {
                    capacity += c.capacity;
                    foreach (var item in c.itemList)
                    {
                        var key = ItemKey(item);
                        if (key == null) continue;
                        var slot = new Dictionary<string, object>
                        {
                            { "slot", offset + item.position },
                            { "item", key },
                            { "amount", item.amount }
                        };
                        if (item.hasCondition) slot["condition"] = Math.Round(item.conditionNormalized, 2);
                        if (IsSingle(item)) slot["uid"] = item.uid.Value.ToString();
                        slots.Add(slot);
                    }
                    offset += c.capacity;
                }
                data["capacity"] = capacity;
                data["slots"] = slots;
                if (IsRealSteamId(owner)) targetId = owner.ToString();
            }

            EnqueueEvent("box_snapshot", "loot", null, null, targetId, data);
        }

        // single items on the ground

        private void RememberPlayerRemoval(BasePlayer player, Item item)
        {
            if (_recentRemovals.Count > 300)
            {
                var cutoff = DateTime.UtcNow.AddSeconds(-10);
                foreach (var k in _recentRemovals.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                    _recentRemovals.Remove(k);
                if (_recentRemovals.Count > 300) _recentRemovals.Clear();
            }
            // moving a weapon between belt and main removes it every time, reuse the entry
            RecentRemoval r;
            if (!_recentRemovals.TryGetValue(item.uid.Value, out r))
            {
                r = new RecentRemoval();
                _recentRemovals[item.uid.Value] = r;
            }
            r.Player = player.userID;
            r.Name = player.displayName ?? "";
            r.At = DateTime.UtcNow;
        }

        // only drops we can put on a player. barrels and npcs drop things too,
        // that would just be noise
        private void OnItemDropped(Item item, BaseEntity entity)
        {
            if (!_config.Categories.Loot || !IsTracked(item)) return;
            // part of a stack thrown on the ground: the new stack is born here
            if (_pendingSplit != null) MatchSplit(item, null);
            RecentRemoval r;
            ulong uid = item.uid.Value;
            if (!_recentRemovals.TryGetValue(uid, out r) || (DateTime.UtcNow - r.At).TotalSeconds > 5) return;
            _recentRemovals.Remove(uid);
            var data = new Dictionary<string, object>
            {
                { "item", ItemKey(item) },
                { "amount", item.amount },
                { "uids", new List<string> { uid.ToString() } },
                { "position", Pos(entity != null ? entity.transform.position : Vector3.zero) }
            };
            if (!IsSingle(item)) data["stack"] = true;
            EnqueueEvent("item_dropped", "loot", r.Player.ToString(), r.Name, null, data);
        }

        private void OnItemPickup(Item item, BasePlayer player)
        {
            if (!_config.Categories.Loot || player == null || !IsTracked(item)) return;
            var data = new Dictionary<string, object>
            {
                { "item", ItemKey(item) },
                { "amount", item.amount },
                { "uids", new List<string> { item.uid.Value.ToString() } },
                { "position", Pos(player.transform.position) }
            };
            if (!IsSingle(item)) data["stack"] = true;
            EnqueueEvent("item_picked_up", "loot", player.UserIDString, player.displayName, null, data);
        }

        // where is item <id> right now (the dashboard asks)

        private static Item FindItemIn(ItemContainer container, ulong uid, int depth = 0)
        {
            if (container == null || container.itemList == null || depth > 3) return null;
            foreach (var item in container.itemList)
            {
                if (item == null) continue;
                if (item.uid.Value == uid) return item;
                var inner = FindItemIn(item.contents, uid, depth + 1);
                if (inner != null) return inner;
            }
            return null;
        }

        private void LocateItem(PendingCommand cmd)
        {
            var data = new Dictionary<string, object>
            {
                { "command_id", cmd.Id },
                { "uid", cmd.Target ?? "" },
                { "found", false }
            };
            string targetId = null;
            ulong uid;
            if (ulong.TryParse(cmd.Target, out uid) && uid != 0)
            {
                var containers = new List<ItemContainer>();
                foreach (var net in BaseNetworkable.serverEntities)
                {
                    var ent = net as BaseEntity;
                    if (ent == null || ent.IsDestroyed) continue;

                    Item found = null;
                    var player = ent as BasePlayer;
                    var world = ent as WorldItem;
                    if (player != null)
                    {
                        if (player.inventory == null) continue;
                        found = FindItemIn(player.inventory.containerMain, uid)
                             ?? FindItemIn(player.inventory.containerBelt, uid)
                             ?? FindItemIn(player.inventory.containerWear, uid);
                    }
                    else if (world != null)
                    {
                        if (world.item == null) continue;
                        found = world.item.uid.Value == uid ? world.item : FindItemIn(world.item.contents, uid);
                    }
                    else
                    {
                        containers.Clear();
                        CollectContainers(ent, containers);
                        foreach (var c in containers)
                        {
                            found = FindItemIn(c, uid);
                            if (found != null) break;
                        }
                    }
                    if (found == null) continue;

                    data["found"] = true;
                    data["item"] = ItemKey(found);
                    data["position"] = Pos(ent.transform.position);
                    if (player != null)
                    {
                        data["where"] = "player";
                        data["holder_id"] = player.UserIDString;
                        data["holder_name"] = player.displayName ?? "";
                        data["online"] = player.IsConnected;
                        data["sleeping"] = player.IsSleeping();
                        data["npc"] = player.IsNpc || !IsRealSteamId(player.userID);
                        if (IsRealSteamId(player.userID)) targetId = player.UserIDString;
                    }
                    else if (world != null)
                    {
                        data["where"] = "ground";
                    }
                    else
                    {
                        var box = CreateBox(ent, ent.net != null ? ent.net.ID.Value : 0);
                        data["where"] = box.Kind;
                        data["container"] = box.Prefab;
                        data["container_id"] = box.LogId.ToString();
                        data["owner_id"] = box.OwnerId != 0 ? box.OwnerId.ToString() : null;
                        data["owner_name"] = box.OwnerName ?? ResolveName(box.OwnerId);
                        if (box.CorpseOf != 0)
                        {
                            data["corpse_of"] = box.CorpseOf.ToString();
                            data["corpse_name"] = ResolveName(box.CorpseOf);
                        }
                        if (IsRealSteamId(box.OwnerId)) targetId = box.OwnerId.ToString();
                    }
                    break;
                }
            }
            EnqueueEvent("item_located", "loot", null, null, targetId, data);
        }

        // building

        private void OnEntityBuilt(Planner planner, GameObject go)
        {
            if (!_config.Categories.Entity || planner == null || go == null) return;
            var owner = planner.GetOwnerPlayer();
            if (owner == null) return;
            var data = new Dictionary<string, object>
            {
                { "prefab", go.name ?? "" },
                { "position", Pos(go.transform.position) }
            };
            try
            {
                var ent = go.ToBaseEntity();
                if (ent != null)
                {
                    data["short"] = ent.ShortPrefabName ?? "";
                    if (ent.net != null) data["net_id"] = ent.net.ID.Value.ToString();
                    var block = ent as BuildingBlock;
                    if (block != null) data["grade"] = GetBuildingGrade(block);
                }
            }
            catch { /* the plain event is enough */ }
            EnqueueEvent("entity_built", "entity", owner.UserIDString, owner.displayName, null, data);
        }

        // twig, wood, stone, metal, hqm. post hook, block.grade is already the new one
        private void OnStructureUpgraded(BuildingBlock block, BasePlayer player)
        {
            if (!_config.Categories.Entity || block == null || player == null) return;
            EnqueueEvent("entity_upgraded", "entity", player.UserIDString, player.displayName,
                block.OwnerID != 0 ? block.OwnerID.ToString() : null,
                new Dictionary<string, object>
                {
                    { "prefab", block.PrefabName ?? "" },
                    { "short", block.ShortPrefabName ?? "" },
                    { "grade", GetBuildingGrade(block) },
                    { "net_id", block.net != null ? block.net.ID.Value.ToString() : null },
                    { "position", Pos(block.transform.position) }
                });
        }

        // hammer demolish (the first minutes after placing, or the admin one)
        private void OnStructureDemolish(DecayEntity entity, BasePlayer player, bool immediate)
        {
            if (!_config.Categories.Entity || entity == null || player == null) return;
            var data = new Dictionary<string, object>
            {
                { "prefab", entity.PrefabName ?? "" },
                { "short", entity.ShortPrefabName ?? "" },
                { "immediate", immediate },
                { "position", Pos(entity.transform.position) }
            };
            var block = entity as BuildingBlock;
            if (block != null) data["grade"] = GetBuildingGrade(block);
            EnqueueEvent("entity_demolished", "entity", player.UserIDString, player.displayName,
                entity.OwnerID != 0 ? entity.OwnerID.ToString() : null, data);
        }

        #endregion

        #region Item origin (PRO)

        // the dashboard sends the shortnames to follow, looked up once per change.
        // empty list: stacks behave as before and the hooks below are off
        private readonly HashSet<int> _originIds = new HashSet<int>();
        private string _originKey = "";
        private bool _originHooksOn;

        private void SetOriginItems(List<string> shortnames)
        {
            string key = shortnames == null ? "" : string.Join(",", shortnames);
            if (key == _originKey) return;
            _originKey = key;
            _originIds.Clear();
            if (shortnames != null)
            {
                foreach (var sn in shortnames)
                {
                    var def = string.IsNullOrEmpty(sn) ? null : ItemManager.FindItemDefinition(sn);
                    if (def != null) _originIds.Add(def.itemid);
                }
            }
            bool on = _originIds.Count > 0;
            if (on != _originHooksOn)
            {
                _originHooksOn = on;
                SetHooks(OriginHooks, on);
                Puts(on ? $"Item origin on ({_originIds.Count} item types)" : "Item origin off");
            }
            if (!on) _pendingSplit = null;
        }

        private bool IsOriginItem(Item item)
        {
            return _originIds.Count > 0 && item != null && item.info != null && item.blueprintTarget == 0
                   && _originIds.Contains(item.info.itemid);
        }

        // single items keep their id anyway, stacks only when they are on the list
        private bool IsTracked(Item item) => IsSingle(item) || IsOriginItem(item);

        private static void NoteStack(Dictionary<string, Dictionary<ulong, int>> map, string key, ulong uid, int amount)
        {
            if (key == null) return;
            Dictionary<ulong, int> ids;
            if (!map.TryGetValue(key, out ids)) map[key] = ids = new Dictionary<ulong, int>();
            ids[uid] = amount;
        }

        private static Dictionary<ulong, int> TakeStack(Dictionary<string, Dictionary<ulong, int>> map, string key)
        {
            Dictionary<ulong, int> ids;
            if (!map.TryGetValue(key, out ids)) return null;
            map.Remove(key);
            return ids;
        }

        // ids that went the way of the count. an id that left and came back in
        // the same tick only changed its slot
        private static List<ulong> StackUids(Dictionary<ulong, int> ids, Dictionary<ulong, int> other)
        {
            if (ids == null) return null;
            List<ulong> list = null;
            foreach (var uid in ids.Keys)
            {
                if (other != null && other.ContainsKey(uid)) continue;
                if (list == null) list = new List<ulong>();
                list.Add(uid);
            }
            return list;
        }

        private void EmitLink(string kind, ulong from, ulong to, string key, int amount, ulong actor)
        {
            var data = new Dictionary<string, object>
            {
                { "kind", kind },
                { "to", to.ToString() },
                { "item", key }
            };
            if (from != 0) data["from"] = from.ToString();
            if (amount > 0) data["amount"] = amount;
            string id = IsRealSteamId(actor) ? actor.ToString() : null;
            EnqueueEvent("item_link", "loot", id, id != null ? ResolveName(actor) : null, null, data);
        }

        private class PendingSplit
        {
            public ulong From;
            public int ItemId;
            public int Amount;
            public string Key;
            public ulong Player;
            public ItemContainer Source;
        }

        private PendingSplit _pendingSplit;
        private Action _clearSplit;

        // runs before rust makes the new stack, so its id is not known yet. the
        // new stack lands in a container or on the ground in the same call, and
        // TrackItemMove or OnItemDropped picks it up there
        private object OnItemSplit(Item item, int amount)
        {
            if (amount <= 0 || !IsOriginItem(item)) return null;
            var owner = item.GetOwnerPlayer();
            _pendingSplit = new PendingSplit
            {
                From = item.uid.Value,
                ItemId = item.info.itemid,
                Amount = amount,
                Key = ItemKey(item),
                Player = owner != null ? owner.userID.Get() : 0UL,
                Source = item.parent
            };
            SetItemAddHook(true);
            if (_clearSplit == null) _clearSplit = () => _pendingSplit = null;
            NextTick(_clearSplit);
            return null;
        }

        private void MatchSplit(Item item, ItemContainer container)
        {
            var split = _pendingSplit;
            if (item.info == null || item.info.itemid != split.ItemId || item.amount != split.Amount || item.uid.Value == split.From) return;
            _pendingSplit = null;

            ulong actor = split.Player;
            if (actor == 0 && container != null && container.playerOwner != null) actor = container.playerOwner.userID;
            EmitLink("split", split.From, item.uid.Value, split.Key, split.Amount, actor);

            // taken out of a box: the box only sees its count drop, the new
            // stack is what left it
            TrackedBox from, to = null;
            if (split.Source == null || !_boxByContainer.TryGetValue(split.Source.uid.Value, out from) || from.Machine) return;
            if (container != null) _boxByContainer.TryGetValue(container.uid.Value, out to);
            if (to != from) NoteStack(from.StackOut, split.Key, item.uid.Value, item.amount);
        }

        // after rust put (part of) source onto destination. the variant
        // without an amount moved the whole source
        private void OnItemStacked(Item destination, Item source, ItemContainer container, int amount = 0)
        {
            if (destination == null || source == null || !IsOriginItem(destination)) return;
            if (amount <= 0) amount = source.amount;
            string key = ItemKey(destination);
            var sourceParent = source.parent;

            ulong actor = 0;
            var p = (container != null ? container.playerOwner : null) ?? (sourceParent != null ? sourceParent.playerOwner : null);
            TrackedBox box;
            if (p != null) actor = p.userID;
            else if (container != null && _boxByContainer.TryGetValue(container.uid.Value, out box) && box.Looters.Count == 1)
                foreach (var k in box.Looters.Keys) actor = k;
            EmitLink("merge", source.uid.Value, destination.uid.Value, key, amount, actor);

            if (container != null && sourceParent != container && _boxByContainer.TryGetValue(container.uid.Value, out box) && !box.Machine)
                NoteStack(box.StackIn, key, source.uid.Value, amount);
            if (sourceParent != null && sourceParent != container && _boxByContainer.TryGetValue(sourceParent.uid.Value, out box) && !box.Machine)
                NoteStack(box.StackOut, key, source.uid.Value, amount);
        }

        // where a stack or a weapon starts: crafted by a player
        private void OnItemCraftFinished(ItemCraftTask task, Item item, ItemCrafter crafter)
        {
            if (item == null || item.info == null) return;
            if (!IsOriginItem(item) && !(IsSingle(item) && item.info.category == ItemCategory.Weapon)) return;
            var player = crafter != null ? crafter.owner : null;
            if (player == null || !IsRealSteamId(player.userID)) return;
            EmitLink("craft", 0, item.uid.Value, ItemKey(item), item.amount, player.userID);
        }

        // inventory view: one player as he is right now, online or asleep

        private void InspectPlayer(PendingCommand cmd)
        {
            var data = new Dictionary<string, object>
            {
                { "command_id", cmd.Id },
                { "steam_id", cmd.Target ?? "" },
                { "found", false }
            };
            ulong id;
            BasePlayer p = null;
            if (ulong.TryParse(cmd.Target, out id) && IsRealSteamId(id))
                p = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);

            if (p != null && !p.IsDestroyed && p.inventory != null)
            {
                data["found"] = true;
                data["name"] = p.displayName ?? "";
                data["online"] = p.IsConnected;
                data["sleeping"] = p.IsSleeping();
                data["dead"] = p.IsDead();
                data["wounded"] = p.IsWounded();
                data["health"] = Math.Round(p.health, 1);
                data["position"] = Pos(p.transform.position);
                var active = p.GetActiveItem();
                if (active != null) data["active_uid"] = active.uid.Value.ToString();
                data["belt"] = SlotsOf(p.inventory.containerBelt);
                data["main"] = SlotsOf(p.inventory.containerMain);
                data["wear"] = SlotsOf(p.inventory.containerWear);

                // a backpack keeps its contents inside the worn item
                var worn = p.inventory.containerWear != null ? p.inventory.containerWear.itemList : null;
                if (worn != null)
                {
                    foreach (var w in worn)
                    {
                        if (!IsBackpack(w) || w.contents == null) continue;
                        data["backpack"] = SlotsOf(w.contents);
                        data["backpack_item"] = ItemKey(w);
                        break;
                    }
                }
            }
            EnqueueEvent("player_snapshot", "loot", null, null, cmd.Target, data);
        }

        // give from the dashboard: target_username carries the shortname,
        // duration_seconds the amount. no chat line, only the pickup notice the
        // player also gets for loot. the result goes back as item_given
        private CmdResult GiveItemTo(PendingCommand cmd)
        {
            int want = (int)Math.Min(Math.Max(cmd.Duration, 0L), 1000000L);
            var def = string.IsNullOrEmpty(cmd.TargetName) ? null : ItemManager.FindItemDefinition(cmd.TargetName);
            var data = new Dictionary<string, object>
            {
                { "command_id", cmd.Id },
                { "item", def != null ? def.shortname : (cmd.TargetName ?? "") },
                { "amount", want }
            };

            ulong id;
            BasePlayer p = null;
            if (ulong.TryParse(cmd.Target, out id) && IsRealSteamId(id))
                p = BasePlayer.FindByID(id) ?? BasePlayer.FindSleeping(id);

            int given = 0;
            string reason = null;
            if (p == null || p.IsDestroyed || p.inventory == null) reason = "not_found";
            else if (p.IsDead()) reason = "dead";
            else if (def == null) reason = "unknown_item";
            else if (want <= 0) reason = "amount";
            else
            {
                data["target_name"] = p.displayName ?? "";
                int stack = Math.Max(1, def.stackable);
                while (given < want)
                {
                    int n = Math.Min(stack, want - given);
                    var item = ItemManager.Create(def, n);
                    if (item == null) { reason = "failed"; break; }
                    if (!p.inventory.GiveItem(item))
                    {
                        // part of it may have gone onto stacks he already had
                        int left = item.amount;
                        item.Remove();
                        given += Math.Max(0, n - left);
                        reason = "full";
                        break;
                    }
                    given += n;
                }
                if (given > 0 && p.IsConnected) p.Command("note.inv", def.itemid, given);
            }

            data["given"] = given;
            if (reason != null) data["reason"] = reason;
            EnqueueEvent("item_given", "admin", null, null, cmd.Target, data);
            Puts($"Gave {given} of {want} {data["item"]} to {cmd.Target}" + (reason != null ? $" ({reason})" : ""));
            return given > 0 ? CmdResult.Done : CmdResult.Failed;
        }

        private static bool IsBackpack(Item item)
        {
            return item != null && item.info != null && item.info.shortname.Contains("backpack");
        }

        private Dictionary<string, object> SlotsOf(ItemContainer container)
        {
            var slots = new List<Dictionary<string, object>>();
            var result = new Dictionary<string, object>
            {
                { "capacity", container != null ? container.capacity : 0 },
                { "slots", slots }
            };
            if (container == null || container.itemList == null) return result;

            foreach (var item in container.itemList)
            {
                var key = ItemKey(item);
                if (key == null) continue;
                var slot = new Dictionary<string, object>
                {
                    { "slot", item.position },
                    { "item", key },
                    { "amount", item.amount },
                    { "uid", item.uid.Value.ToString() }
                };
                if (IsTracked(item)) slot["tracked"] = true;
                if (item.hasCondition) slot["condition"] = Math.Round(item.conditionNormalized, 2);
                if (item.skin != 0) slot["skin"] = item.skin.ToString();

                var gun = item.GetHeldEntity() as BaseProjectile;
                if (gun != null && gun.primaryMagazine != null)
                {
                    slot["ammo"] = gun.primaryMagazine.contents;
                    if (gun.primaryMagazine.ammoType != null) slot["ammo_type"] = gun.primaryMagazine.ammoType.shortname;
                }

                // attachments, armour inserts, water in a bottle ...
                if (!IsBackpack(item) && item.contents != null && item.contents.itemList != null && item.contents.itemList.Count > 0)
                {
                    var mods = new List<string>();
                    foreach (var m in item.contents.itemList)
                    {
                        var mk = ItemKey(m);
                        if (mk != null) mods.Add(mk);
                    }
                    slot["mods"] = mods;
                }
                slots.Add(slot);
            }
            return result;
        }

        #endregion

        #region Access + trust

        // who may legitimately touch a base. a raider who gets in, auths on the
        // cupboard or is pulled into the owner's team would otherwise show up as
        // "authed" / "team" in the loot log. so we remember when a building was
        // raided (foreign explosive or fire damage, foreign kills on parts) and
        // when someone authed or joined a team. memory only, gone on reload.

        private const double RaidActiveMinutes = 30;   // no hit for this long = raid over
        private const double RaidMemoryHours = 6;      // how long a finished raid still matters
        private const double TrustSlackSeconds = 120;  // an auth right before the first hit counts too

        private class BuildingRaidState
        {
            public DateTime First;
            public DateTime Last;
            public readonly HashSet<ulong> Attackers = new HashSet<ulong>();
        }

        private class TrustMark
        {
            public DateTime At;
            public bool DuringRaid;
            public bool Raider;
            public ulong TeamId;
        }

        private readonly Dictionary<ulong, BuildingRaidState> _buildingRaids = new Dictionary<ulong, BuildingRaidState>();
        private readonly Dictionary<PairKey, TrustMark> _tcAuth = new Dictionary<PairKey, TrustMark>();   // cupboard + player
        private readonly Dictionary<ulong, TrustMark> _teamJoin = new Dictionary<ulong, TrustMark>();
        private readonly Dictionary<PairKey, DateTime> _doorLogged = new Dictionary<PairKey, DateTime>(); // door + player, keeps door spam down

        private static readonly HashSet<string> RaidThrowables = new HashSet<string>
        {
            "explosive.timed", "explosive.satchel", "grenade.beancan", "grenade.f1", "grenade.molotov"
        };

        private static ulong BuildingIdOf(BaseEntity e)
        {
            if (e == null) return 0;
            var de = e as DecayEntity;
            if (de != null && de.buildingID != 0) return de.buildingID;
            try
            {
                var priv = e.GetBuildingPrivilege();
                if (priv != null) return priv.buildingID;
            }
            catch { }
            return 0;
        }

        private static ulong NetIdOf(BaseNetworkable e)
        {
            return e != null && e.net != null ? e.net.ID.Value : 0UL;
        }

        private BuildingRaidState ActiveOrRecentRaid(ulong buildingId)
        {
            if (buildingId == 0) return null;
            BuildingRaidState s;
            if (!_buildingRaids.TryGetValue(buildingId, out s)) return null;
            if ((DateTime.UtcNow - s.Last).TotalHours > RaidMemoryHours) return null;
            return s;
        }

        private bool IsUnderRaid(ulong buildingId)
        {
            var s = ActiveOrRecentRaid(buildingId);
            return s != null && (DateTime.UtcNow - s.Last).TotalMinutes <= RaidActiveMinutes;
        }

        private void MarkBuildingRaided(BaseEntity target, BasePlayer attacker)
        {
            if (attacker == null || attacker.IsNpc || !IsRealSteamId(attacker.userID)) return;
            ulong bid = BuildingIdOf(target);
            if (bid == 0) return;

            var now = DateTime.UtcNow;
            BuildingRaidState s;
            if (!_buildingRaids.TryGetValue(bid, out s) || (now - s.Last).TotalMinutes > RaidActiveMinutes)
            {
                if (_buildingRaids.Count > 2000) PruneTrust();
                s = new BuildingRaidState { First = now };
                _buildingRaids[bid] = s;
            }
            s.Last = now;
            s.Attackers.Add(attacker.userID);
        }

        private void PruneTrust()
        {
            var now = DateTime.UtcNow;
            foreach (var k in _buildingRaids.Where(kv => (now - kv.Value.Last).TotalHours > RaidMemoryHours).Select(kv => kv.Key).ToList())
                _buildingRaids.Remove(k);
            foreach (var k in _tcAuth.Where(kv => (now - kv.Value.At).TotalHours > 48).Select(kv => kv.Key).ToList())
                _tcAuth.Remove(k);
            foreach (var k in _doorLogged.Where(kv => (now - kv.Value).TotalMinutes > 5).Select(kv => kv.Key).ToList())
                _doorLogged.Remove(k);
        }

        // Relation() plus the raid check: team and authed only count when that
        // trust existed before the raid on this building started
        private string TrustRelation(BasePlayer player, ulong ownerId, BaseEntity entity, Dictionary<string, object> data)
        {
            Dictionary<string, object> trust;
            string rel = TrustRelation(player, ownerId, entity, out trust);
            if (trust != null && data != null) data["trust"] = trust;
            return rel;
        }

        private string TrustRelation(BasePlayer player, ulong ownerId, BaseEntity entity, out Dictionary<string, object> trust)
        {
            trust = null;
            string rel = Relation(player, ownerId, entity);
            if (player == null || (rel != "team" && rel != "authed")) return rel;
            try
            {
                var raid = ActiveOrRecentRaid(BuildingIdOf(entity));
                if (raid == null) return rel;

                string reason = raid.Attackers.Contains(player.userID) ? "raider" : null;

                TrustMark mark = null;
                if (rel == "authed")
                {
                    BuildingPrivlidge priv = null;
                    try { priv = entity != null ? entity.GetBuildingPrivilege() : null; } catch { }
                    if (priv != null) _tcAuth.TryGetValue(new PairKey(NetIdOf(priv), player.userID), out mark);
                }
                else
                {
                    _teamJoin.TryGetValue(player.userID, out mark);
                    if (mark != null && mark.TeamId != player.currentTeam) mark = null;
                }

                DateTime since = DateTime.MinValue;
                if (mark != null)
                {
                    since = mark.At;
                    if (reason == null && (mark.Raider || mark.DuringRaid || mark.At >= raid.First.AddSeconds(-TrustSlackSeconds)))
                        reason = mark.Raider ? "raider" : "during_raid";
                }
                if (reason == null) return rel;

                var t = new Dictionary<string, object>
                {
                    { "via", rel == "authed" ? "tc" : "team" },
                    { "reason", reason },
                    { "raid_started", Iso(raid.First) }
                };
                if (since != DateTime.MinValue) t["since"] = Iso(since);
                trust = t;
                return "foreign";
            }
            catch
            {
                trust = null;
                return rel;
            }
        }

        private Dictionary<string, object> PrivData(BuildingPrivlidge priv)
        {
            ulong owner = priv.OwnerID;
            return new Dictionary<string, object>
            {
                { "tc_id", NetIdOf(priv).ToString() },
                { "building_id", priv.buildingID.ToString() },
                { "owner_id", owner != 0 ? owner.ToString() : null },
                { "owner_name", ResolveName(owner) },
                { "position", Pos(priv.transform.position) }
            };
        }

        private static string OwnerIdOrNull(BaseEntity e) => e.OwnerID != 0 ? e.OwnerID.ToString() : null;

        private void LogTcAuth(BuildingPrivlidge priv, ulong userId, BasePlayer by)
        {
            if (priv == null || priv.IsDestroyed || !priv.IsAuthed(userId)) return;
            ulong bid = priv.buildingID;
            var raid = ActiveOrRecentRaid(bid);
            var mark = new TrustMark
            {
                At = DateTime.UtcNow,
                DuringRaid = IsUnderRaid(bid),
                Raider = raid != null && raid.Attackers.Contains(userId)
            };
            if (_tcAuth.Count > 5000) PruneTrust();
            _tcAuth[new PairKey(NetIdOf(priv), userId)] = mark;

            if (!_config.Categories.Entity) return;
            var data = PrivData(priv);
            data["during_raid"] = mark.DuringRaid;
            if (mark.Raider) data["raider"] = true;
            if (by != null && by.userID != userId)
            {
                data["by_id"] = by.UserIDString;
                data["by_name"] = by.displayName ?? "";
            }
            if (priv.OwnerID != 0) data["relation"] = priv.OwnerID == userId ? "owner" : "other";
            EnqueueEvent("tc_authorized", "entity", userId.ToString(), ResolveName(userId), OwnerIdOrNull(priv), data);
        }

        // pre hooks: check on the next tick whether the auth actually happened
        private void OnCupboardAuthorize(BuildingPrivlidge priv, BasePlayer player)
        {
            if (priv == null || player == null) return;
            ulong uid = player.userID;
            NextTick(() => LogTcAuth(priv, uid, player));
        }

        // somebody authorizes another player (cupboard "assign")
        private void OnCupboardAssign(BuildingPrivlidge priv, ulong targetId, BasePlayer by)
        {
            if (priv == null || targetId == 0) return;
            NextTick(() => LogTcAuth(priv, targetId, by));
        }

        private void OnCupboardDeauthorize(BuildingPrivlidge priv, BasePlayer player)
        {
            if (!_config.Categories.Entity || priv == null || player == null) return;
            _tcAuth.Remove(new PairKey(NetIdOf(priv), player.userID));
            EnqueueEvent("tc_deauthorized", "entity", player.UserIDString, player.displayName, OwnerIdOrNull(priv), PrivData(priv));
        }

        private void OnCupboardClearList(BuildingPrivlidge priv, BasePlayer player)
        {
            if (!_config.Categories.Entity || priv == null || player == null) return;
            ulong tcId = NetIdOf(priv);
            foreach (var k in _tcAuth.Keys.Where(k => k.A == tcId).ToList())
                _tcAuth.Remove(k);
            var data = PrivData(priv);
            data["during_raid"] = IsUnderRaid(priv.buildingID);
            EnqueueEvent("tc_cleared", "entity", player.UserIDString, player.displayName, OwnerIdOrNull(priv), data);
        }

        private Dictionary<string, object> TeamData(RelationshipManager.PlayerTeam team)
        {
            var members = new List<string>();
            if (team.members != null)
                foreach (var m in team.members) members.Add(m.ToString());
            return new Dictionary<string, object>
            {
                { "team_id", team.teamID.ToString() },
                { "leader_id", team.teamLeader != 0 ? team.teamLeader.ToString() : null },
                { "leader_name", ResolveName(team.teamLeader) },
                { "members", members }
            };
        }

        private static string LeaderOrNull(RelationshipManager.PlayerTeam team) => team.teamLeader != 0 ? team.teamLeader.ToString() : null;

        private void OnTeamAcceptInvite(RelationshipManager.PlayerTeam team, BasePlayer player)
        {
            if (team == null || player == null) return;
            ulong teamId = team.teamID;
            NextTick(() =>
            {
                if (player == null || player.currentTeam != teamId) return;
                // checked per base at loot time, see TrustRelation
                _teamJoin[player.userID] = new TrustMark { At = DateTime.UtcNow, TeamId = teamId };
                if (!_config.Categories.Entity) return;
                EnqueueEvent("team_joined", "entity", player.UserIDString, player.displayName, LeaderOrNull(team), TeamData(team));
            });
        }

        private void OnTeamLeave(RelationshipManager.PlayerTeam team, BasePlayer player)
        {
            if (team == null || player == null) return;
            _teamJoin.Remove(player.userID);
            if (!_config.Categories.Entity) return;
            EnqueueEvent("team_left", "entity", player.UserIDString, player.displayName, LeaderOrNull(team), TeamData(team));
        }

        private void OnTeamKick(RelationshipManager.PlayerTeam team, BasePlayer player, ulong target)
        {
            if (team == null || target == 0) return;
            _teamJoin.Remove(target);
            if (!_config.Categories.Entity) return;
            var data = TeamData(team);
            if (player != null)
            {
                data["by_id"] = player.UserIDString;
                data["by_name"] = player.displayName ?? "";
            }
            EnqueueEvent("team_kicked", "entity", target.ToString(), ResolveName(target), LeaderOrNull(team), data);
        }

        // what a lock or door sits on, and whose it is
        private static ulong LockOwner(BaseEntity lockOrDoor, out BaseEntity host)
        {
            host = lockOrDoor?.GetParentEntity() ?? lockOrDoor;
            ulong owner = host != null && host.OwnerID != 0 ? host.OwnerID : (lockOrDoor != null ? lockOrDoor.OwnerID : 0UL);
            if (!IsRealSteamId(owner))
            {
                try
                {
                    var priv = host?.GetBuildingPrivilege();
                    if (priv != null && IsRealSteamId(priv.OwnerID)) owner = priv.OwnerID;
                }
                catch { }
            }
            return owner;
        }

        private Dictionary<string, object> LockData(BaseEntity lockOrDoor, BaseEntity host, ulong owner)
        {
            return new Dictionary<string, object>
            {
                { "entity", host?.ShortPrefabName ?? "" },
                { "entity_id", NetIdOf(host).ToString() },
                { "owner_id", owner != 0 ? owner.ToString() : null },
                { "owner_name", ResolveName(owner) },
                { "position", Pos((host ?? lockOrDoor).transform.position) }
            };
        }

        // shared by code entered / code changed
        private void LogCodeLock(string type, CodeLock codeLock, BasePlayer player, Action<Dictionary<string, object>> extra)
        {
            BaseEntity host;
            ulong owner = LockOwner(codeLock, out host);
            var data = LockData(codeLock, host, owner);
            extra(data);
            var on = codeLock.GetParentEntity() ?? codeLock;
            data["relation"] = TrustRelation(player, owner, on, data);
            if (IsUnderRaid(BuildingIdOf(on))) data["during_raid"] = true;
            EnqueueEvent(type, "entity", player.UserIDString, player.displayName, owner != 0 ? owner.ToString() : null, data);
        }

        // pre hook, runs before the code is checked. the code itself is never logged
        private void OnCodeEntered(CodeLock codeLock, BasePlayer player, string code)
        {
            if (!_config.Categories.Entity || codeLock == null || player == null) return;
            bool ok = !string.IsNullOrEmpty(code) && code == codeLock.code;
            bool guest = !ok && !string.IsNullOrEmpty(code) && code == codeLock.guestCode;
            LogCodeLock("codelock_entered", codeLock, player, data =>
            {
                data["success"] = ok || guest;
                if (guest) data["guest"] = true;
            });
        }

        private void OnCodeChanged(BasePlayer player, CodeLock codeLock, string newCode, bool isGuestCode)
        {
            if (!_config.Categories.Entity || codeLock == null || player == null) return;
            LogCodeLock("codelock_changed", codeLock, player, data => data["guest"] = isGuestCode);
        }

        // only foreign opens, owners open their doors all day. so the owner
        // check comes first, before anything is looked up or allocated
        private void OnDoorOpened(Door door, BasePlayer player)
        {
            if (!_config.Categories.Entity || door == null || player == null || player.IsNpc) return;
            BaseEntity host;
            ulong owner = LockOwner(door, out host);
            if (!IsRealSteamId(owner) || owner == player.userID) return;
            Dictionary<string, object> trust;
            string rel = TrustRelation(player, owner, door, out trust);
            if (rel != "foreign") return;

            var key = new PairKey(NetIdOf(door), player.userID);
            DateTime last;
            if (_doorLogged.TryGetValue(key, out last) && (DateTime.UtcNow - last).TotalSeconds < 60) return;
            if (_doorLogged.Count > 3000) PruneTrust();
            _doorLogged[key] = DateTime.UtcNow;

            var data = LockData(door, host, owner);
            if (trust != null) data["trust"] = trust;
            data["entity"] = door.ShortPrefabName ?? "";
            data["entity_id"] = NetIdOf(door).ToString();
            data["relation"] = rel;
            var slot = door.GetSlot(BaseEntity.Slot.Lock);
            data["lock"] = slot != null ? slot.ShortPrefabName : "";
            if (IsUnderRaid(BuildingIdOf(door))) data["during_raid"] = true;
            EnqueueEvent("door_opened", "entity", player.UserIDString, player.displayName, owner.ToString(), data);
        }

        private void LogExplosive(BasePlayer player, string item, string how, Vector3 pos, Item from = null)
        {
            if (!_config.Categories.Raid || player == null || player.IsNpc || string.IsNullOrEmpty(item)) return;
            var data = new Dictionary<string, object>
            {
                { "item", item },
                { "how", how },
                { "position", Pos(pos) }
            };
            // the stack in his hand, so the origin of the charge can be followed
            if (from != null && IsOriginItem(from))
            {
                data["uids"] = new List<string> { from.uid.Value.ToString() };
                data["stack"] = true;
            }
            EnqueueEvent("explosive_used", "raid", player.UserIDString, player.displayName, null, data);
        }

        private void OnExplosiveThrown(BasePlayer player, BaseEntity entity, ThrownWeapon item) => LogThrowable(player, entity, item, "thrown");

        private void OnExplosiveDropped(BasePlayer player, BaseEntity entity, ThrownWeapon item) => LogThrowable(player, entity, item, "placed");

        private void LogThrowable(BasePlayer player, BaseEntity entity, ThrownWeapon item, string how)
        {
            var held = item?.GetItem();
            string sn = held?.info?.shortname;
            if (sn != null && RaidThrowables.Contains(sn))
                LogExplosive(player, sn, how, entity != null ? entity.transform.position : player.transform.position, held);
        }

        private void OnRocketLaunched(BasePlayer player, BaseEntity entity)
        {
            if (player == null || entity == null) return;
            string sn;
            switch (entity.ShortPrefabName)
            {
                case "rocket_basic": sn = "ammo.rocket.basic"; break;
                case "rocket_hv": sn = "ammo.rocket.hv"; break;
                case "rocket_fire": sn = "ammo.rocket.fire"; break;
                default: return; // smoke, mlrs ...
            }
            LogExplosive(player, sn, "rocket", player.transform.position);
        }

        // player_death without a player attacker: what got him
        private void AddDeathCause(BasePlayer victim, HitInfo info, Dictionary<string, object> data)
        {
            Rust.DamageType type = victim.lastDamage;
            if (info?.damageTypes != null)
            {
                var major = info.damageTypes.GetMajorityDamageType();
                if (major != Rust.DamageType.Generic || info.damageTypes.Total() > 0f) type = major;
            }
            data["cause"] = DamageName(type);

            var ini = info?.Initiator;
            if (ini != null && ini != victim && !(ini is BasePlayer))
            {
                data["killer"] = ini.ShortPrefabName ?? "";
                if (IsRealSteamId(ini.OwnerID))
                {
                    data["killer_owner_id"] = ini.OwnerID.ToString();
                    data["killer_owner_name"] = ResolveName(ini.OwnerID);
                }
            }

            // bled out after being downed: who downed him
            var last = victim.lastAttacker as BasePlayer;
            if (last != null && last != victim && !last.IsNpc && IsRealSteamId(last.userID))
            {
                data["last_attacker_id"] = last.UserIDString;
                data["last_attacker_name"] = last.displayName ?? "";
            }
        }

        #endregion

        #region Anticheat (PRO)

        // only what the server itself can see of a cheater: rust's antihack
        // violations (fly, speed, noclip ...) plus shooting statistics (head shot
        // share, long range hits, hits through cover, fire rate above the
        // weapon's limit). collected per player in 30 s buckets and sent as
        // ac_violation / ac_stats, the dashboard turns that into a trust score.
        // runs only while the backend says anticheat: true on the command poll,
        // i.e. PRO servers with a backend that knows the category

        private const float AcLongRange = 150f;    // m, counts as a long range hit
        private const float AcWallCheckMax = 100f; // m, beyond that bullet drop makes the line test unreliable
        private const int AcRapidWindow = 10;      // shots per fire rate sample

        private bool _acEnabled;
        private Timer _acTimer;

        private class AcViolation
        {
            public int Count;
            public float Sum;
            public float Max;
            public Vector3 Position;
        }

        private class AcWeapon
        {
            public int Shots;
            public int Hits;
            public int Headshots;
        }

        private class AcStats
        {
            public string Name;
            public int Shots;
            public int PvpHits;
            public int PvpHeadshots;
            public int NpcHits;
            public int NpcHeadshots;
            public int LongHits;
            public int LongHeadshots;
            public float MaxDistance;
            public int WallHits;
            public int Rapid;
            public readonly Dictionary<string, AcViolation> Violations = new Dictionary<string, AcViolation>();
            public readonly Dictionary<string, AcWeapon> Weapons = new Dictionary<string, AcWeapon>();
            public readonly Dictionary<string, int> RapidWeapons = new Dictionary<string, int>();
            public readonly List<Dictionary<string, object>> WallSamples = new List<Dictionary<string, object>>();

            public AcWeapon Weapon(string shortname)
            {
                AcWeapon w;
                if (!Weapons.TryGetValue(shortname, out w)) Weapons[shortname] = w = new AcWeapon();
                return w;
            }
        }

        // the last AcRapidWindow trigger pulls of one weapon, as a ring
        private class ShotTimes
        {
            public ulong Player;
            public readonly float[] Times = new float[AcRapidWindow];
            public int Head;
            public int Count;
        }

        private readonly Dictionary<ulong, AcStats> _acStats = new Dictionary<ulong, AcStats>();
        private readonly Dictionary<ulong, ShotTimes> _acShotTimes = new Dictionary<ulong, ShotTimes>(); // weapon item uid

        // AntiHackType as "flyhack" etc., built once per value
        private static readonly string[] ViolationNames = new string[64];

        private static string ViolationName(AntiHackType type)
        {
            int i = (int)type;
            if (i < 0 || i >= ViolationNames.Length) return type.ToString().ToLowerInvariant();
            return ViolationNames[i] ?? (ViolationNames[i] = type.ToString().ToLowerInvariant());
        }

        private int _acWallMask = -1;
        private int AcWallMask => _acWallMask != -1 ? _acWallMask : (_acWallMask = LayerMask.GetMask("Construction", "Terrain", "World"));

        private void SetAnticheat(bool enabled)
        {
            if (enabled == _acEnabled) return;
            _acEnabled = enabled;
            // OnWeaponFired / OnPlayerAttack run on every shot and hit
            SetHooks(AnticheatHooks, enabled);
            _acTimer?.Destroy();
            _acTimer = null;
            if (enabled)
            {
                _acTimer = Every(30f, FlushAnticheat);
                Puts("Anticheat data collection on");
            }
            else
            {
                _acStats.Clear();
                _acShotTimes.Clear();
                Puts("Anticheat data collection off");
            }
        }

        private AcStats AcFor(BasePlayer player)
        {
            AcStats s;
            if (!_acStats.TryGetValue(player.userID, out s))
            {
                s = new AcStats();
                _acStats[player.userID] = s;
            }
            s.Name = player.displayName ?? "";
            return s;
        }

        private static bool AcTrack(BasePlayer player)
        {
            return player != null && !player.IsNpc && IsRealSteamId(player.userID);
        }

        // rust's antihack found something (it may also kick on its own)
        private void OnPlayerViolation(BasePlayer player, AntiHackType type, float amount)
        {
            if (!_acEnabled || !AcTrack(player)) return;
            var s = AcFor(player);
            string key = ViolationName(type);
            AcViolation v;
            if (!s.Violations.TryGetValue(key, out v))
            {
                v = new AcViolation { Position = player.transform.position };
                s.Violations[key] = v;
            }
            v.Count++;
            v.Sum += amount;
            if (amount > v.Max) v.Max = amount;
        }

        private void OnWeaponFired(BaseProjectile projectile, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot projectiles)
        {
            if (!_acEnabled || projectile == null || !AcTrack(player)) return;
            var s = AcFor(player);
            int n = projectiles?.projectiles != null ? Math.Max(1, projectiles.projectiles.Count) : 1;
            s.Shots += n;
            var item = projectile.GetItem();
            string sn = item?.info?.shortname ?? projectile.ShortPrefabName ?? "?";
            s.Weapon(sn).Shots += n;

            // fire rate: 10 trigger pulls in less than 75 % of the weapon's
            // minimum time. averaging over 10 shots ignores network bunching
            float delay = projectile.repeatDelay;
            if (item == null || delay < 0.05f) return;
            ulong pid = player.userID;
            ShotTimes q;
            if (!_acShotTimes.TryGetValue(item.uid.Value, out q))
            {
                if (_acShotTimes.Count > 2000) _acShotTimes.Clear();
                q = new ShotTimes { Player = pid };
                _acShotTimes[item.uid.Value] = q;
            }
            else if (q.Player != pid)
            {
                // the weapon changed hands, start over
                q.Player = pid;
                q.Head = 0;
                q.Count = 0;
            }
            float now = UnityEngine.Time.realtimeSinceStartup;
            q.Times[(q.Head + q.Count) % AcRapidWindow] = now;
            q.Count++;
            if (q.Count < AcRapidWindow) return;
            float span = now - q.Times[q.Head];
            q.Head = (q.Head + 1) % AcRapidWindow;
            q.Count--;
            if (span < (AcRapidWindow - 1) * delay * 0.75f)
            {
                s.Rapid++;
                int r;
                s.RapidWeapons.TryGetValue(sn, out r);
                s.RapidWeapons[sn] = r + 1;
                q.Head = 0;
                q.Count = 0;
            }
        }

        private void OnPlayerAttack(BasePlayer attacker, HitInfo info)
        {
            if (!_acEnabled || info == null || !AcTrack(attacker) || !info.IsProjectile()) return;
            var target = info.HitEntity as BasePlayer;
            if (target == null || target == attacker) return;

            var s = AcFor(attacker);
            bool head = info.isHeadshot || info.boneArea == HitArea.Head;
            bool npc = target.IsNpc || !IsRealSteamId(target.userID);
            Vector3 from = attacker.eyes != null ? attacker.eyes.position : info.PointStart;
            float dist = Vector3.Distance(from, info.HitPositionWorld);

            string sn = WeaponItem(info) ?? "?";
            var w = s.Weapon(sn);
            w.Hits++;
            if (head) w.Headshots++;

            if (npc)
            {
                s.NpcHits++;
                if (head) s.NpcHeadshots++;
                return;
            }

            s.PvpHits++;
            if (head) s.PvpHeadshots++;
            if (dist > s.MaxDistance) s.MaxDistance = dist;
            if (dist >= AcLongRange)
            {
                s.LongHits++;
                if (head) s.LongHeadshots++;
            }

            // the straight line from the shooter's eyes to the hit is blocked by
            // terrain, rock or a building: shot through cover
            if (dist <= 2f || dist > AcWallCheckMax) return;
            Vector3 dir = (info.HitPositionWorld - from).normalized;
            RaycastHit hit;
            if (!Physics.Linecast(from + dir * 0.3f, info.HitPositionWorld - dir * 0.4f, out hit, AcWallMask)) return;
            s.WallHits++;
            if (s.WallSamples.Count >= 5) return;
            s.WallSamples.Add(new Dictionary<string, object>
            {
                { "target_id", target.UserIDString },
                { "target_name", target.displayName ?? "" },
                { "distance", Math.Round(dist, 1) },
                { "blocked_by", hit.collider != null ? (hit.collider.gameObject?.name ?? "") : "" },
                { "weapon", sn },
                { "position", Pos(from) }
            });
        }

        private static int AcPing(BasePlayer p)
        {
            try
            {
                if (p == null || p.net == null || p.net.connection == null) return -1;
                return Network.Net.sv.GetAveragePing(p.net.connection);
            }
            catch { return -1; }
        }

        private void FlushAnticheat()
        {
            if (!_acEnabled || _acStats.Count == 0) return;
            // cleared even when something throws, otherwise the next flush
            // would send the same numbers again
            try
            {
                foreach (var kv in _acStats) EmitAnticheat(kv.Key, kv.Value);
            }
            finally
            {
                _acStats.Clear();
            }
        }

        private void EmitAnticheat(ulong steamId, AcStats s)
        {
            string sid = steamId.ToString();
            var online = BasePlayer.FindByID(steamId);

            foreach (var v in s.Violations)
            {
                EnqueueEvent("ac_violation", "anticheat", sid, s.Name, null, new Dictionary<string, object>
                {
                    { "type", v.Key },
                    { "count", v.Value.Count },
                    { "amount_sum", Math.Round(v.Value.Sum, 2) },
                    { "amount_max", Math.Round(v.Value.Max, 2) },
                    { "position", Pos(v.Value.Position) },
                    { "ping", AcPing(online) }
                });
            }

            if (s.Shots == 0 && s.PvpHits == 0 && s.NpcHits == 0) return;
            var weapons = new Dictionary<string, object>();
            foreach (var w in s.Weapons)
                weapons[w.Key] = new Dictionary<string, int> { { "shots", w.Value.Shots }, { "hits", w.Value.Hits }, { "hs", w.Value.Headshots } };
            var data = new Dictionary<string, object>
            {
                { "shots", s.Shots },
                { "pvp_hits", s.PvpHits },
                { "pvp_hs", s.PvpHeadshots },
                { "npc_hits", s.NpcHits },
                { "npc_hs", s.NpcHeadshots },
                { "long_hits", s.LongHits },
                { "long_hs", s.LongHeadshots },
                { "max_dist", Math.Round(s.MaxDistance, 1) },
                { "wall_hits", s.WallHits },
                { "rapid", s.Rapid },
                { "weapons", weapons }
            };
            if (s.RapidWeapons.Count > 0) data["rapid_weapons"] = new Dictionary<string, int>(s.RapidWeapons);
            if (s.WallSamples.Count > 0) data["wall_samples"] = new List<Dictionary<string, object>>(s.WallSamples);
            EnqueueEvent("ac_stats", "anticheat", sid, s.Name, null, data);
        }

        #endregion

        #region Farming

        private class FarmBag
        {
            public string Name;
            public readonly Dictionary<string, int> Items = new Dictionary<string, int>();
        }

        private readonly Dictionary<ulong, FarmBag> _farming = new Dictionary<ulong, FarmBag>();

        private void RecordFarming(BasePlayer player, string shortname, int amount)
        {
            if (player == null || string.IsNullOrEmpty(shortname) || amount <= 0) return;
            FarmBag bag;
            if (!_farming.TryGetValue(player.userID, out bag))
            {
                bag = new FarmBag { Name = player.displayName ?? "" };
                _farming[player.userID] = bag;
            }
            int have;
            bag.Items.TryGetValue(shortname, out have);
            bag.Items[shortname] = have + amount;
        }

        private void OnDispenserGather(ResourceDispenser dispenser, BaseEntity entity, Item item)
        {
            if (!_config.Categories.Farming || item?.info == null) return;
            RecordFarming(entity as BasePlayer, item.info.shortname, item.amount);
        }

        private void OnDispenserBonus(ResourceDispenser dispenser, BaseEntity entity, Item item) => OnDispenserGather(dispenser, entity, item);

        private void OnCollectiblePickup(CollectibleEntity collectible, BasePlayer player)
        {
            if (!_config.Categories.Farming || collectible == null || player == null) return;
            foreach (var itemAmount in collectible.itemList)
            {
                if (itemAmount.itemDef == null || itemAmount.amount <= 0) continue;
                RecordFarming(player, itemAmount.itemDef.shortname, (int)itemAmount.amount);
            }
        }

        private void OnGrowableGathered(GrowableEntity growable, Item item, BasePlayer player)
        {
            if (!_config.Categories.Farming || item?.info == null || player == null) return;
            RecordFarming(player, item.info.shortname, item.amount);
        }

        private void FlushFarmingBuffer()
        {
            if (_farming.Count == 0) return;
            try
            {
                foreach (var kv in _farming)
                {
                    var items = new List<Dictionary<string, object>>();
                    int total = 0;
                    foreach (var it in kv.Value.Items)
                    {
                        items.Add(new Dictionary<string, object> { { "item", it.Key }, { "amount", it.Value } });
                        total += it.Value;
                    }
                    if (items.Count == 0) continue;
                    EnqueueEvent("farming_gathered", "farming", kv.Key.ToString(), kv.Value.Name, null,
                        new Dictionary<string, object> { { "items", items }, { "total_items", total } });
                }
            }
            finally
            {
                _farming.Clear();
            }
        }

        #endregion

        #region Admin

        // june 2026: arg.FullString became a StringView whose ToString() throws
        // on an empty command line. fall back to joining Args
        private static string SafeArgsString(ConsoleSystem.Arg arg)
        {
            if (arg == null) return "";
            try { return arg.FullString.ToString() ?? ""; }
            catch { }
            return arg.Args != null && arg.Args.Length > 0 ? string.Join(" ", arg.Args) : "";
        }

        private static string SafeCmdName(ConsoleSystem.Arg arg)
        {
            try { return arg?.cmd?.FullName ?? ""; }
            catch { return ""; }
        }

        private void OnServerCommand(ConsoleSystem.Arg arg)
        {
            if (!_config.Categories.Admin || arg == null) return;
            var player = arg.Connection?.player as BasePlayer;
            if (player == null || !IsStaff(player)) return;
            EnqueueEvent("admin_command", "admin", player.UserIDString, player.displayName, null,
                new Dictionary<string, object>
                {
                    { "command", SafeCmdName(arg) },
                    { "args", SafeArgsString(arg) }
                });
        }

        private void OnPlayerReported(BasePlayer reporter, string targetName, string targetId, string subject, string message, string type)
        {
            if (reporter == null) return;
            EnqueueEvent("player_reported", "admin", reporter.UserIDString, reporter.displayName, targetId,
                new Dictionary<string, object>
                {
                    { "target_name", targetName ?? "" },
                    { "subject", subject ?? "" },
                    { "message", message ?? "" },
                    { "report_type", type ?? "" }
                });
            Puts($"F7 report: {reporter.displayName} reported {targetName} ({targetId}), {type}: {subject}");
        }

        #endregion

        #region Screens: building blocks

        private const string CuiWarnBanner = "SA_WarnBanner";
        private const string CuiWarnOverlay = "SA_WarnOverlay";
        private const string CuiWarnCard = "SA_WarnCard";
        private const string CuiWarnAck = "SA_WarnAckBtn";
        private const string CuiWelcomeOverlay = "SA_WelcomeOverlay";
        private const string CuiWelcomeCard = "SA_WelcomeCard";
        private const string CuiWelcomeAck = "SA_WelcomeAckBtn";
        private const string CuiDiscordOverlay = "SA_DiscordOverlay";
        private const string CuiDiscordCard = "SA_DiscordCard";

        // the client loads it itself. if that fails the wordmark next to it still shows
        private const string LogoUrl = "https://survivaladmins.aurexion.de/favicon-128.png";

        private const string Amber = "0.95 0.55 0.05";
        private const string Blurple = "0.345 0.396 0.949";
        private const string FontBold = "robotocondensed-bold.ttf";
        private const string FontRegular = "robotocondensed-regular.ttf";

        // frozen players (hard warn, welcome, discord gate) and where they stand
        private readonly Dictionary<ulong, Vector3> _frozenPositions = new Dictionary<ulong, Vector3>();
        private readonly List<ulong> _frozenWork = new List<ulong>();

        private static void Panel(CuiElementContainer c, string parent, string color, string min, string max,
            string name = null, bool cursor = false)
        {
            c.Add(new CuiPanel
            {
                Image = { Color = color },
                RectTransform = { AnchorMin = min, AnchorMax = max },
                CursorEnabled = cursor
            }, parent, name);
        }

        private static void Label(CuiElementContainer c, string parent, string text, int size, bool bold, TextAnchor align,
            string color, string min, string max, string name = null)
        {
            c.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Font = bold ? FontBold : FontRegular, Align = align, Color = color },
                RectTransform = { AnchorMin = min, AnchorMax = max }
            }, parent, name);
        }

        private static void Button(CuiElementContainer c, string parent, string name, string command, string text, int size,
            string min, string max)
        {
            c.Add(new CuiButton
            {
                Button = { Command = command, Color = Amber + " 1" },
                Text = { Text = text, FontSize = size, Font = FontBold, Align = TextAnchor.MiddleCenter, Color = "0.05 0.05 0.05 1" },
                RectTransform = { AnchorMin = min, AnchorMax = max }
            }, parent, name);
        }

        private static void Image(CuiElementContainer c, string parent, string name, string url, string min, string max)
        {
            c.Add(new CuiElement
            {
                Name = name,
                Parent = parent,
                Components =
                {
                    new CuiRawImageComponent { Url = url },
                    new CuiRectTransformComponent { AnchorMin = min, AnchorMax = max }
                }
            });
        }

        // backdrop, card and the accent lines at the top and bottom
        private static CuiElementContainer Card(string overlay, string card, string accent, string overlayMin,
            string cardMin, string cardMax, bool cursor)
        {
            var c = new CuiElementContainer();
            Panel(c, "Overlay", "0.02 0.03 0.05 0.93", overlayMin, "1 1", overlay, cursor);
            Panel(c, overlay, "0.07 0.07 0.09 1", cardMin, cardMax, card);
            Panel(c, card, accent + " 1", "0 0.965", "1 1");
            Panel(c, card, accent + " 0.3", "0 0", "1 0.008");
            return c;
        }

        // dark box with an accent bar on the left and the text in it
        private static void TextBox(CuiElementContainer c, string card, string name, string accent, string min, string max,
            string barMax, string text, int size, string textMin, string textMax)
        {
            Panel(c, card, "0.11 0.11 0.14 1", min, max, name);
            Panel(c, name, accent + " 0.7", "0 0", barMax);
            Label(c, name, text, size, false, TextAnchor.UpperLeft, "0.9 0.9 0.9 1", textMin, textMax);
        }

        // pin the player where he stands and pause the speed / fly checks the
        // pinning would trip
        private void Freeze(BasePlayer player)
        {
            _frozenPositions[player.userID] = player.transform.position;
            try
            {
                player.PauseSpeedHackDetection();
                player.PauseFlyHackDetection();
            }
            catch { }
        }

        // every 0.2 s: whoever drifted from his frozen spot goes back
        private void EnforceFreezePositions()
        {
            if (_frozenPositions.Count == 0) return;
            _frozenWork.Clear();
            _frozenWork.AddRange(_frozenPositions.Keys);
            foreach (var id in _frozenWork)
            {
                var player = BasePlayer.FindByID(id);
                if (player == null || !player.IsConnected)
                {
                    _frozenPositions.Remove(id);
                    _hardWarnCommandIds.Remove(id);
                    continue;
                }

                Vector3 frozenPos;
                if (!_frozenPositions.TryGetValue(id, out frozenPos)
                    || Vector3.Distance(player.transform.position, frozenPos) <= 0.5f) continue;
                player.MovePosition(frozenPos);
                player.SendNetworkUpdateImmediate();
                try { player.ClientRPC(RpcTarget.Player("ForcePositionTo", player), frozenPos); }
                catch { }
            }
        }

        #endregion

        #region Warnings

        // hard warned (frozen) players: steam id, command id
        private readonly Dictionary<ulong, string> _hardWarnCommandIds = new Dictionary<ulong, string>();

        // soft warn: banner top center for one player, gone after 20 s
        private void ShowSoftWarnBanner(BasePlayer player, string message)
        {
            if (player == null) return;
            CuiHelper.DestroyUi(player, CuiWarnBanner);

            var c = new CuiElementContainer();
            Panel(c, "Overlay", "0.06 0.06 0.08 0.95", "0.22 0.885", "0.78 0.975", CuiWarnBanner);
            Panel(c, CuiWarnBanner, Amber + " 1", "0 0.9", "1 1");
            Label(c, CuiWarnBanner, "SERVER WARNING", 10, true, TextAnchor.MiddleCenter, "1 1 1 1", "0 0.9", "1 1");
            Label(c, CuiWarnBanner, message, 13, false, TextAnchor.MiddleCenter, "0.9 0.9 0.9 1", "0.03 0.05", "0.97 0.85");
            CuiHelper.AddUi(player, c);

            timer.Once(20f, () =>
            {
                if (player != null && player.IsConnected) CuiHelper.DestroyUi(player, CuiWarnBanner);
            });
        }

        private void ShowGlobalWarnBanner(string message)
        {
            foreach (var player in BasePlayer.activePlayerList)
                if (player != null && !player.IsNpc) ShowSoftWarnBanner(player, message);
        }

        // hard warn: full screen card, the player is frozen. the button only
        // shows after 10 s, so nobody clicks it away unread
        private void ShowHardWarnModal(BasePlayer player, string message, string commandId)
        {
            if (player == null) return;
            CleanupPlayerWarning(player.userID);
            _hardWarnCommandIds[player.userID] = commandId;
            Freeze(player);

            string date = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
            string playerName = player.displayName ?? player.UserIDString;

            var c = Card(CuiWarnOverlay, CuiWarnCard, Amber, "0 0", "0.28 0.18", "0.72 0.84", true);
            Label(c, CuiWarnCard, "SURVIVALADMINS", 8, true, TextAnchor.MiddleLeft, Amber + " 0.6", "0.05 0.915", "0.6 0.96");
            Label(c, CuiWarnCard, date, 8, false, TextAnchor.MiddleRight, "0.4 0.4 0.45 1", "0.4 0.915", "0.95 0.96");
            Panel(c, CuiWarnCard, "0.2 0.2 0.25 1", "0.04 0.895", "0.96 0.905");
            Label(c, CuiWarnCard, playerName, 20, true, TextAnchor.MiddleLeft, Amber + " 1", "0.05 0.79", "0.95 0.88");
            Label(c, CuiWarnCard, "you have received an official server warning", 10, false, TextAnchor.MiddleLeft,
                "0.5 0.5 0.55 1", "0.05 0.735", "0.95 0.785");
            Panel(c, CuiWarnCard, "0.18 0.18 0.22 1", "0.04 0.72", "0.96 0.728");
            TextBox(c, CuiWarnCard, "SA_WarnMsgBox", Amber, "0.04 0.3", "0.96 0.715", "0.012 1", message, 13, "0.03 0.05", "0.97 0.95");
            Panel(c, CuiWarnCard, "0.18 0.18 0.22 1", "0.04 0.288", "0.96 0.296");
            Label(c, CuiWarnCard, "movement disabled: read the warning above", 9, false, TextAnchor.MiddleLeft,
                "0.35 0.35 0.4 1", "0.05 0.235", "0.75 0.28");
            Label(c, CuiWarnCard, "please wait...", 10, false, TextAnchor.MiddleCenter, "0.3 0.3 0.35 1", "0.15 0.07", "0.85 0.2", CuiWarnAck);
            CuiHelper.AddUi(player, c);

            timer.Once(10f, () =>
            {
                if (player == null || !player.IsConnected || !_hardWarnCommandIds.ContainsKey(player.userID)) return;
                CuiHelper.DestroyUi(player, CuiWarnAck);
                var btn = new CuiElementContainer();
                Button(btn, CuiWarnCard, CuiWarnAck, $"sa.warn.ack {commandId}", "I HAVE READ AND UNDERSTOOD THIS WARNING", 11, "0.15 0.07", "0.85 0.2");
                CuiHelper.AddUi(player, btn);
            });

            Puts($"Hard warn shown to {playerName} ({player.UserIDString}), command {commandId}");
        }

        private void CleanupPlayerWarning(ulong playerId)
        {
            _frozenPositions.Remove(playerId);
            _hardWarnCommandIds.Remove(playerId);

            var player = BasePlayer.FindByID(playerId);
            if (player != null && player.IsConnected)
            {
                CuiHelper.DestroyUi(player, CuiWarnBanner);
                CuiHelper.DestroyUi(player, CuiWarnOverlay);
            }
        }

        // the button on the hard warn card
        [ConsoleCommand("sa.warn.ack")]
        private void CcWarnAck(ConsoleSystem.Arg arg)
        {
            var player = arg.Connection?.player as BasePlayer;
            if (player == null) return;
            string commandId = arg.GetString(0);
            if (string.IsNullOrEmpty(commandId)) return;

            // has to match the warning we actually showed
            string shownId;
            if (!_hardWarnCommandIds.TryGetValue(player.userID, out shownId) || shownId != commandId)
            {
                Puts($"Warn ack from {player.displayName} does not match: expected {shownId}, got {commandId}");
                return;
            }

            Puts($"{player.displayName} acknowledged hard warning {commandId}");
            CleanupPlayerWarning(player.userID);
            // "done" makes a db trigger update player_warnings
            ConfirmCommands(new List<string> { commandId }, $"warn ack {commandId}");
            EnqueueEvent("warn_acknowledged", "admin", player.UserIDString, player.displayName, null,
                new Dictionary<string, object>
                {
                    { "command_id", commandId },
                    { "warn_type", "hard" }
                });
        }

        #endregion

        #region Welcome screen

        // pushed by the backend on every command poll, null until the first one
        private WelcomeConfig _welcomeConfig;

        // looking at the welcome card right now (frozen + god mode)
        private readonly HashSet<ulong> _welcomeActive = new HashSet<ulong>();

        // test sends from the dashboard on screen: steam id, command id
        private readonly Dictionary<ulong, string> _welcomeTestIds = new Dictionary<ulong, string>();

        // clicked the button once. "first join" means until they acknowledge,
        // not just the first connect
        private readonly HashSet<ulong> _welcomeSeen = new HashSet<ulong>();
        private const string WelcomeDataFile = "SurvivalAdminsWelcome";

        // commandId null = real first join, the ack marks them as seen.
        // commandId set = test from the dashboard, the ack confirms the command
        // and leaves the seen list alone
        private void ShowWelcomeScreen(BasePlayer player, WelcomeConfig cfg, string commandId)
        {
            if (player == null || cfg == null) return;

            CleanupWelcome(player.userID);
            _welcomeActive.Add(player.userID);
            if (commandId != null) _welcomeTestIds[player.userID] = commandId;
            Freeze(player);

            string title = string.IsNullOrEmpty(cfg.Title) ? "Welcome to the server" : cfg.Title;
            string body = string.IsNullOrEmpty(cfg.Body) ? "Welcome! We're glad you're here. Have fun and play fair." : cfg.Body;
            string button = string.IsNullOrEmpty(cfg.ButtonLabel) ? "Let's go!" : cfg.ButtonLabel;
            string token = string.IsNullOrEmpty(commandId) ? "organic" : commandId;

            var c = Card(CuiWelcomeOverlay, CuiWelcomeCard, Amber, "0 0", "0.28 0.2", "0.72 0.82", true);
            Image(c, CuiWelcomeCard, "SA_WelcomeLogo", LogoUrl, "0.05 0.9", "0.105 0.96");
            Label(c, CuiWelcomeCard, "SurvivalAdmins", 13, true, TextAnchor.MiddleLeft, Amber + " 1", "0.12 0.9", "0.7 0.96");
            Panel(c, CuiWelcomeCard, "0.2 0.2 0.25 1", "0.04 0.88", "0.96 0.888");
            Label(c, CuiWelcomeCard, title, 22, true, TextAnchor.MiddleLeft, "1 1 1 1", "0.05 0.78", "0.95 0.87");
            TextBox(c, CuiWelcomeCard, "SA_WelcomeBody", Amber, "0.04 0.235", "0.96 0.76", "0.012 1", body, 13, "0.03 0.04", "0.97 0.96");
            Button(c, CuiWelcomeCard, CuiWelcomeAck, $"sa.welcome.ack {token}", button, 13, "0.3 0.06", "0.7 0.18");
            CuiHelper.AddUi(player, c);

            Puts($"Welcome screen shown to {player.displayName} ({player.UserIDString}), token {token}");
        }

        private void CleanupWelcome(ulong playerId)
        {
            bool wasActive = _welcomeActive.Remove(playerId);
            _welcomeTestIds.Remove(playerId);
            // a hard warn keeps its own freeze
            if (wasActive && !_hardWarnCommandIds.ContainsKey(playerId))
                _frozenPositions.Remove(playerId);

            var player = BasePlayer.FindByID(playerId);
            if (player != null && player.IsConnected)
                CuiHelper.DestroyUi(player, CuiWelcomeOverlay);
        }

        // the button on the welcome card. it carries the token the card was
        // drawn with, anything else was typed by hand and is ignored
        [ConsoleCommand("sa.welcome.ack")]
        private void CcWelcomeAck(ConsoleSystem.Arg arg)
        {
            var player = arg.Connection?.player as BasePlayer;
            if (player == null || !_welcomeActive.Contains(player.userID)) return;

            string token = arg.GetString(0);
            string testId;
            bool isTest = _welcomeTestIds.TryGetValue(player.userID, out testId);
            if (isTest ? token != testId : !string.IsNullOrEmpty(token) && token != "organic") return;

            CleanupWelcome(player.userID);
            if (isTest)
            {
                ConfirmCommands(new List<string> { testId }, $"welcome test {testId}");
                Puts($"{player.displayName} acknowledged the welcome test {testId}");
                return;
            }
            _welcomeSeen.Add(player.userID);
            SaveWelcomeSeen();
            Puts($"{player.displayName} acknowledged the welcome screen");
        }

        private void LoadWelcomeSeen()
        {
            try
            {
                var stored = Interface.Oxide.DataFileSystem.ReadObject<WelcomeFile>(WelcomeDataFile);
                LoadIds(_welcomeSeen, stored?.Seen);
                Puts($"Loaded {_welcomeSeen.Count} welcome acknowledgement(s)");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the welcome list: {ex.Message}");
            }
        }

        private void SaveWelcomeSeen()
        {
            try { Interface.Oxide.DataFileSystem.WriteObject(WelcomeDataFile, new WelcomeFile { Seen = IdStrings(_welcomeSeen) }); }
            catch (Exception ex) { PrintWarning($"Could not save the welcome list: {ex.Message}"); }
        }

        private static void LoadIds(HashSet<ulong> into, List<string> ids)
        {
            into.Clear();
            if (ids == null) return;
            foreach (var s in ids)
            {
                ulong id;
                if (ulong.TryParse(s, out id)) into.Add(id);
            }
        }

        private static List<string> IdStrings(IEnumerable<ulong> ids)
        {
            var list = new List<string>();
            foreach (var id in ids) list.Add(id.ToString());
            return list;
        }

        #endregion

        #region Discord gate (PRO)

        // pushed by the backend on every command poll. while it's on, unlinked
        // players are frozen behind it until /salink works, and the welcome
        // screen is not shown
        private DiscordGateConfig _discordGate;

        private bool GateOn => _discordGate != null && _discordGate.Enabled && !string.IsNullOrEmpty(_discordGate.InviteUrl);

        // held at the gate right now (frozen + god mode)
        private readonly HashSet<ulong> _discordGateActive = new HashSet<ulong>();

        // known to be linked, so they are never gated or looked up again. a
        // player only gets linked through /salink in game, so this catches every
        // local link. the backend check is a backstop for a fresh data file
        private readonly HashSet<ulong> _discordLinkedSeen = new HashSet<ulong>();
        private const string LinkedDataFile = "SurvivalAdminsDiscordLinked";

        private class GateStrings
        {
            public string Title;
            public string Body;      // {0} = invite
            public string ChatIntro;
            public string ChatLink;
            public string ChatSteps;
            public string ScanHint;
        }

        // by client language. steam reports norwegian as "no", so no / nb / nn all
        // land in nb. anything else gets english
        private static readonly Dictionary<string, GateStrings> GateTexts = new Dictionary<string, GateStrings>
        {
            ["de"] = new GateStrings
            {
                Title = "Discord-Verlinkung erforderlich",
                Body =
                    "Dieser Server verlangt, dass du deinen Discord-Account verknüpfst, bevor du spielen kannst.\n\n" +
                    "1. Scanne den QR-Code rechts mit dem Handy, um unserem Discord beizutreten.\n" +
                    "   (oder im Browser öffnen: {0})\n" +
                    "2. Schreibe in Discord  /link  und du erhältst einen Code.\n" +
                    "3. Öffne hier den Chat (Enter-Taste) und schreibe:\n" +
                    "   /salink <code>\n\n" +
                    "Mit der Verknüpfung akzeptierst du die Serverregeln.\n" +
                    "Du bist eingefroren, bis die Verknüpfung abgeschlossen ist.",
                ChatIntro = "Auf diesem Server ist eine Discord-Verlinkung Pflicht.",
                ChatLink = "Beitreten",
                ChatSteps = "Schreibe dann /link in Discord und /salink <code> hier im Spiel.",
                ScanHint = "Mit dem Handy scannen zum Beitreten"
            },
            ["fr"] = new GateStrings
            {
                Title = "Liaison Discord requise",
                Body =
                    "Ce serveur exige que tu lies ton compte Discord avant de pouvoir jouer.\n\n" +
                    "1. Scanne le QR à droite avec ton téléphone pour rejoindre notre Discord.\n" +
                    "   (ou ouvre dans le navigateur : {0})\n" +
                    "2. Sur Discord, tape  /link  pour obtenir ton code.\n" +
                    "3. Ouvre le chat ici (touche Entrée) et tape :\n" +
                    "   /salink <code>\n\n" +
                    "En te liant, tu acceptes les règles du serveur.\n" +
                    "Tu es figé jusqu'à la fin de la liaison.",
                ChatIntro = "La liaison Discord est obligatoire sur ce serveur.",
                ChatLink = "Rejoindre",
                ChatSteps = "Tape ensuite /link sur Discord puis /salink <code> ici en jeu.",
                ScanHint = "Scanne avec ton téléphone pour rejoindre"
            },
            ["ru"] = new GateStrings
            {
                Title = "Требуется привязка Discord",
                Body =
                    "На этом сервере нужно привязать аккаунт Discord, прежде чем играть.\n\n" +
                    "1. Отсканируй QR-код справа телефоном, чтобы зайти в наш Discord.\n" +
                    "   (или открой в браузере: {0})\n" +
                    "2. В Discord введи  /link  и получи код.\n" +
                    "3. Открой здесь чат (клавиша Enter) и введи:\n" +
                    "   /salink <код>\n\n" +
                    "Привязывая аккаунт, ты принимаешь правила сервера.\n" +
                    "Ты заморожен до завершения привязки.",
                ChatIntro = "На этом сервере привязка Discord обязательна.",
                ChatLink = "Присоединиться",
                ChatSteps = "Затем введи /link в Discord и /salink <код> здесь в игре.",
                ScanHint = "Отсканируй телефоном, чтобы зайти"
            },
            ["nb"] = new GateStrings
            {
                Title = "Discord-kobling kreves",
                Body =
                    "Denne serveren krever at du kobler Discord-kontoen din før du kan spille.\n\n" +
                    "1. Skann QR-koden til høyre med telefonen for å bli med i Discord-en vår.\n" +
                    "   (eller åpne i nettleseren: {0})\n" +
                    "2. Skriv  /link  i Discord for å få koden din.\n" +
                    "3. Åpne chatten her (Enter-tasten) og skriv:\n" +
                    "   /salink <kode>\n\n" +
                    "Ved å koble til godtar du serverreglene.\n" +
                    "Du er frosset til koblingen er fullført.",
                ChatIntro = "Discord-kobling er obligatorisk på denne serveren.",
                ChatLink = "Bli med",
                ChatSteps = "Skriv så /link i Discord og /salink <kode> her i spillet.",
                ScanHint = "Skann med telefonen for å bli med"
            },
            ["en"] = new GateStrings
            {
                Title = "Discord linking required",
                Body =
                    "This server requires you to link your Discord account before you can play.\n\n" +
                    "1. Scan the QR on the right with your phone to join our Discord.\n" +
                    "   (or open in a browser: {0})\n" +
                    "2. In Discord, type  /link  to get your code.\n" +
                    "3. Open the chat here (press Enter) and type:\n" +
                    "   /salink <code>\n\n" +
                    "By linking you accept the server rules.\n" +
                    "You are frozen until linking is complete.",
                ChatIntro = "Discord linking is required on this server.",
                ChatLink = "Join",
                ChatSteps = "Then run /link in Discord and /salink <code> here in-game.",
                ScanHint = "Scan with your phone to join"
            }
        };

        private GateStrings GateTextsFor(BasePlayer player)
        {
            string code = "en";
            try { code = (lang.GetLanguage(player.UserIDString) ?? "en").ToLowerInvariant(); }
            catch { }
            if (code.StartsWith("de")) return GateTexts["de"];
            if (code.StartsWith("fr")) return GateTexts["fr"];
            if (code.StartsWith("ru")) return GateTexts["ru"];
            if (code.StartsWith("no") || code.StartsWith("nb") || code.StartsWith("nn")) return GateTexts["nb"];
            return GateTexts["en"];
        }

        // linked (local cache, then one backend check): nothing happens.
        // everyone else gets the gate a moment later
        private void TryShowDiscordGate(BasePlayer player)
        {
            if (player == null) return;
            var pid = player.userID;
            if (_discordLinkedSeen.Contains(pid)) return;

            // a network error counts as unlinked: the owner wants linking enforced
            CheckDiscordLinked(player.UserIDString, linked =>
            {
                if (linked)
                {
                    _discordLinkedSeen.Add(pid);
                    SaveDiscordLinked();
                    return;
                }
                // wait until the client is out of the loading screen, like the welcome
                timer.Once(5.0f, () =>
                {
                    var p = BasePlayer.FindByID(pid);
                    if (p != null && p.IsConnected && GateOn && !_discordLinkedSeen.Contains(pid) && !_discordGateActive.Contains(pid))
                        ShowDiscordGate(p, _discordGate.InviteUrl);
                });
            });
        }

        private void CheckDiscordLinked(string steamId, Action<bool> onResult)
        {
            string payload = JsonConvert.SerializeObject(new Dictionary<string, object> { { "steam_id", steamId } });
            Post("/discord/is-linked", payload, 10f, (code, response) =>
            {
                bool linked = false;
                if (code != 0 && !string.IsNullOrEmpty(response))
                {
                    try
                    {
                        var obj = JsonConvert.DeserializeObject<Dictionary<string, object>>(response);
                        object v;
                        if (obj != null && obj.TryGetValue("linked", out v) && v is bool) linked = (bool)v;
                    }
                    catch { }
                }
                onResult(linked);
            });
        }

        private void ShowDiscordGate(BasePlayer player, string invite)
        {
            if (player == null || string.IsNullOrEmpty(invite)) return;

            CleanupDiscordGate(player.userID);
            _discordGateActive.Add(player.userID);
            Freeze(player);

            var s = GateTextsFor(player);

            // a phone scan is the one way in that needs no typing at all
            string qrUrl = "https://api.qrserver.com/v1/create-qr-code/?size=300x300&margin=10&data=" + Uri.EscapeDataString(invite);

            // the backdrop only covers the top 70 %, chat has to stay usable for
            // /salink. no CursorEnabled either: that puts the client into ui mode
            // and eats the chat key, opening chat brings the cursor anyway
            var c = Card(CuiDiscordOverlay, CuiDiscordCard, Blurple, "0 0.3", "0.27 0.37", "0.73 0.97", false);
            Image(c, CuiDiscordCard, "SA_DiscordLogo", LogoUrl, "0.05 0.9", "0.1 0.955");
            Label(c, CuiDiscordCard, "SurvivalAdmins", 13, true, TextAnchor.MiddleLeft, Blurple + " 1", "0.115 0.9", "0.7 0.955");
            Panel(c, CuiDiscordCard, "0.2 0.2 0.25 1", "0.04 0.88", "0.96 0.888");
            Label(c, CuiDiscordCard, s.Title, 21, true, TextAnchor.MiddleLeft, "1 1 1 1", "0.05 0.78", "0.95 0.87");
            TextBox(c, CuiDiscordCard, "SA_DiscordBody", Blurple, "0.04 0.07", "0.58 0.76", "0.02 1",
                string.Format(s.Body, invite), 12, "0.05 0.03", "0.97 0.97");
            // white plate behind the qr code (quiet zone). roughly square on 16:9,
            // the slight stretch is within the qr error correction
            Panel(c, CuiDiscordCard, "1 1 1 1", "0.62 0.20", "0.95 0.62", "SA_DiscordQrBg");
            Image(c, "SA_DiscordQrBg", "SA_DiscordQr", qrUrl, "0.07 0.07", "0.93 0.93");
            Label(c, CuiDiscordCard, s.ScanHint, 12, true, TextAnchor.MiddleCenter, Blurple + " 1", "0.60 0.1", "0.97 0.18");
            CuiHelper.AddUi(player, c);

            // cui buttons can't open urls, chat can. rust only turns a url into a
            // link when it stands alone on its line
            if (player.IsConnected)
            {
                player.ChatMessage($"[SurvivalAdmins] {s.ChatIntro}");
                player.ChatMessage($"[SurvivalAdmins] {s.ChatLink}:");
                player.ChatMessage(invite);
                player.ChatMessage($"[SurvivalAdmins] {s.ChatSteps}");
            }

            Puts($"Discord gate shown to {player.displayName} ({player.UserIDString})");
        }

        // no Resume*HackDetection here: that doesn't exist in this game version,
        // the pause runs out by itself
        private void CleanupDiscordGate(ulong playerId)
        {
            bool wasActive = _discordGateActive.Remove(playerId);
            // don't take a hard warn's or the welcome's freeze away
            if (wasActive && !_hardWarnCommandIds.ContainsKey(playerId) && !_welcomeActive.Contains(playerId))
                _frozenPositions.Remove(playerId);

            var player = BasePlayer.FindByID(playerId);
            if (player != null && player.IsConnected)
                CuiHelper.DestroyUi(player, CuiDiscordOverlay);
        }

        private void LoadDiscordLinked()
        {
            try
            {
                var stored = Interface.Oxide.DataFileSystem.ReadObject<LinkedFile>(LinkedDataFile);
                LoadIds(_discordLinkedSeen, stored?.Linked);
                Puts($"Loaded {_discordLinkedSeen.Count} discord link(s)");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the discord link list: {ex.Message}");
            }
        }

        private void SaveDiscordLinked()
        {
            try { Interface.Oxide.DataFileSystem.WriteObject(LinkedDataFile, new LinkedFile { Linked = IdStrings(_discordLinkedSeen) }); }
            catch (Exception ex) { PrintWarning($"Could not save the discord link list: {ex.Message}"); }
        }

        [ChatCommand("salink")]
        private void CmdSaLink(BasePlayer player, string command, string[] args)
        {
            if (player == null) return;
            if (args == null || args.Length < 1 || string.IsNullOrEmpty(args[0]))
            {
                player.ChatMessage("[SurvivalAdmins] Usage: /salink <code>  (get the code by running /link in Discord)");
                return;
            }

            string payload = JsonConvert.SerializeObject(new Dictionary<string, object>
            {
                { "steam_id", player.UserIDString },
                { "code", args[0].Trim() }
            });
            Post("/discord/link-verify", payload, 10f, (code, response) =>
            {
                if (code == 0)
                {
                    player.ChatMessage("[SurvivalAdmins] Could not reach the link service. Try again in a moment.");
                    return;
                }

                bool ok = false;
                string reason = null;
                if (!string.IsNullOrEmpty(response))
                {
                    try
                    {
                        var obj = JsonConvert.DeserializeObject<Dictionary<string, object>>(response);
                        object v;
                        if (obj != null && obj.TryGetValue("ok", out v) && v is bool) ok = (bool)v;
                        if (obj != null && obj.TryGetValue("reason", out v)) reason = v?.ToString();
                    }
                    catch { }
                }

                if (ok)
                {
                    player.ChatMessage("[SurvivalAdmins] Your Discord account is now linked.");
                    // remember it and let them move right away
                    _discordLinkedSeen.Add(player.userID);
                    SaveDiscordLinked();
                    CleanupDiscordGate(player.userID);
                    return;
                }

                switch (reason)
                {
                    case "invalid_code":
                        player.ChatMessage("[SurvivalAdmins] That code is invalid or expired. Run /link in Discord again.");
                        break;
                    case "wrong_server":
                        player.ChatMessage("[SurvivalAdmins] That code belongs to a different server.");
                        break;
                    default:
                        player.ChatMessage("[SurvivalAdmins] Linking failed. Please try again.");
                        break;
                }
            });
        }

        #endregion

        #region Raid: base buckets

        // one bucket per attacker + base owner, emitted as raid_damage once the
        // attacker stopped hitting for raid_aggregation_seconds
        private class RaidBucket
        {
            public string AttackerId;
            public string AttackerName;
            public ulong VictimOwner;
            public string VictimOwnerName;
            public Vector3 LastHitPosition;
            public DateTime StartedAt;
            public DateTime LastHitAt;
            public int StructuresDamaged;
            public int StructuresDestroyed;
            public readonly Dictionary<string, int> Explosives = new Dictionary<string, int>();
            public readonly Dictionary<string, int> StructuresByType = new Dictionary<string, int>();
            public bool SelfDamage;
        }

        private readonly Dictionary<PairKey, RaidBucket> _raids = new Dictionary<PairKey, RaidBucket>();
        private readonly List<PairKey> _staleKeys = new List<PairKey>();

        // victim = owner of the base (tool cupboard), cached per entity for a
        // minute so the spatial cupboard lookup doesn't run on every hit
        private class OwnerCacheEntry
        {
            public ulong Owner;
            public DateTime At;
        }

        private readonly Dictionary<ulong, OwnerCacheEntry> _victimOwnerCache = new Dictionary<ulong, OwnerCacheEntry>();

        // runs for every damage tick, so the cheap OwnerID test comes first.
        // OwnerID 0 only counts for clear building types (decay edge cases where
        // the cupboard died and took the ownership along), world spawns like
        // barrels and crates have 0 too. anything a player owns can take raid
        // damage: walls, doors, boxes, ovens, bags, locks, signs, traps ...
        private static bool IsStructuralTarget(BaseCombatEntity entity)
        {
            if (entity == null) return false;
            if (entity.OwnerID == 0)
                return entity is BuildingBlock || entity is Door || entity is BuildingPrivlidge;
            // cows, sheep and chickens get an owner from their trough, they are
            // animals and not part of a base
            return !(entity is BasePlayer) && !(entity is BaseNpc) && !(entity is Rust.Ai.Gen2.BaseNPC2);
        }

        // the victim is the cupboard owner of the base, not whoever placed the
        // block. otherwise one raid splits over several "victims"
        private ulong ResolveVictimOwner(BaseCombatEntity entity)
        {
            if (entity == null) return 0;
            ulong key = entity.net != null ? entity.net.ID.Value : 0;
            OwnerCacheEntry c;
            if (key != 0 && _victimOwnerCache.TryGetValue(key, out c) && (DateTime.UtcNow - c.At).TotalSeconds < 60)
                return c.Owner;

            ulong owner = entity.OwnerID;
            try
            {
                var priv = entity.GetBuildingPrivilege();
                if (priv != null && priv.OwnerID != 0) owner = priv.OwnerID;
            }
            catch { /* keep the entity owner */ }

            if (key != 0)
            {
                if (_victimOwnerCache.Count > 5000) _victimOwnerCache.Clear();
                _victimOwnerCache[key] = new OwnerCacheEntry { Owner = owner, At = DateTime.UtcNow };
            }
            return owner;
        }

        // no attacker on death = it fell after the part under it went. if the same
        // base had a raid bucket within 20 s and 60 m, that raider gets it
        private void TryAttributeCollapse(BaseCombatEntity entity)
        {
            if (entity == null || entity.net == null || _raids.Count == 0) return;
            ulong victim = ResolveVictimOwner(entity);
            var pos = entity.transform.position;
            RaidBucket best = null;
            foreach (var b in _raids.Values)
            {
                if (b.VictimOwner != victim) continue;
                if ((DateTime.UtcNow - b.LastHitAt).TotalSeconds > 20) continue;
                if (Vector3.Distance(b.LastHitPosition, pos) > 60f) continue;
                if (best == null || b.LastHitAt > best.LastHitAt) best = b;
            }
            if (best == null) return;

            ulong netId = entity.net.ID.Value;
            if (!MarkDestroyed(netId)) return;

            best.StructuresDestroyed++;
            EmitEntity(new EntityDamageState
            {
                AttackerId = best.AttackerId,
                AttackerName = best.AttackerName,
                EntityNetId = netId,
                EntityPrefab = entity.ShortPrefabName ?? "unknown",
                BuildingGrade = GetBuildingGrade(entity),
                VictimOwnerId = best.VictimOwner.ToString(),
                VictimOwnerName = best.VictimOwnerName,
                Position = pos,
                StartedAt = DateTime.UtcNow,
                LastHitAt = DateTime.UtcNow,
                SelfDamage = best.SelfDamage,
                Collapse = true
            }, true);
        }

        private static bool IsExplosiveDamage(HitInfo info)
        {
            if (info?.damageTypes == null) return false;
            var major = info.damageTypes.GetMajorityDamageType();
            return major == Rust.DamageType.Explosion
                || major == Rust.DamageType.Heat
                || major == Rust.DamageType.AntiVehicle;
        }

        private void RecordRaidDamage(BasePlayer attacker, BaseCombatEntity target, HitInfo info, bool destroyed)
        {
            ulong victimId = ResolveVictimOwner(target);
            var key = new PairKey(attacker.userID, victimId);

            RaidBucket b;
            if (!_raids.TryGetValue(key, out b))
            {
                b = new RaidBucket
                {
                    AttackerId = attacker.UserIDString,
                    AttackerName = attacker.displayName,
                    VictimOwner = victimId,
                    VictimOwnerName = ResolveName(victimId),
                    StartedAt = DateTime.UtcNow,
                    SelfDamage = IsSelfOrTeammate(attacker, victimId)
                };
                _raids[key] = b;
            }
            b.LastHitAt = DateTime.UtcNow;
            b.LastHitPosition = target.transform.position;
            b.StructuresDamaged++;
            if (destroyed) b.StructuresDestroyed++;

            Bump(b.StructuresByType, target.ShortPrefabName ?? "unknown");
            Bump(b.Explosives, WeaponPrefab(info) ?? "unknown");
        }

        private static void Bump(Dictionary<string, int> counts, string key)
        {
            int have;
            counts.TryGetValue(key, out have);
            counts[key] = have + 1;
        }

        private void FlushStaleRaids()
        {
            if (_raids.Count == 0) return;
            var cutoff = DateTime.UtcNow.AddSeconds(-_config.RaidAggregationSeconds);
            _staleKeys.Clear();
            foreach (var kv in _raids)
                if (kv.Value.LastHitAt < cutoff) _staleKeys.Add(kv.Key);
            foreach (var key in _staleKeys)
            {
                EmitRaid(_raids[key]);
                _raids.Remove(key);
            }
            _staleKeys.Clear();
        }

        private void FlushAllRaids()
        {
            foreach (var b in _raids.Values) EmitRaid(b);
            _raids.Clear();
        }

        private void EmitRaid(RaidBucket b)
        {
            string victimId = b.VictimOwner.ToString();
            EnqueueEvent("raid_damage", "raid", b.AttackerId, b.AttackerName, victimId,
                new Dictionary<string, object>
                {
                    { "victim_owner_id", victimId },
                    { "victim_owner_name", b.VictimOwnerName },
                    { "structures_damaged", b.StructuresDamaged },
                    { "structures_destroyed", b.StructuresDestroyed },
                    { "structures_by_type", b.StructuresByType },
                    { "explosives", b.Explosives },
                    { "duration_seconds", Math.Round((b.LastHitAt - b.StartedAt).TotalSeconds, 1) },
                    { "position", Pos(b.LastHitPosition) },
                    { "self_damage", b.SelfDamage }
                });
        }

        #endregion

        #region Raid: per entity buckets

        // one bucket per attacker + entity, emitted as entity_damaged / entity_destroyed
        private class EntityDamageState
        {
            public PairKey Key;
            public string AttackerId;
            public string AttackerName;
            public ulong EntityNetId;
            public string EntityPrefab;
            public string BuildingGrade;       // twig / wood / stone / metal / hqm or ""
            public string VictimOwnerId;
            public string VictimOwnerName;
            public Vector3 Position;
            public DateTime StartedAt;
            public DateTime LastHitAt;
            public float TotalDamage;
            public int HitCount;
            public readonly Dictionary<string, int> DamageTypes = new Dictionary<string, int>();
            public readonly Dictionary<string, int> Weapons = new Dictionary<string, int>();
            public bool SelfDamage;
            public bool Collapse;
        }

        private readonly Dictionary<PairKey, EntityDamageState> _entityDamage = new Dictionary<PairKey, EntityDamageState>();
        // entity net id, the bucket hit last. saves OnEntityKill searching them all
        private readonly Dictionary<ulong, EntityDamageState> _lastHitOn = new Dictionary<ulong, EntityDamageState>();

        // net ids entity_destroyed already went out for. OnEntityDeath and
        // OnEntityKill both fire, this keeps it to one. oldest drop out at 5000
        private const int DestroyedDedupCap = 5000;
        private readonly HashSet<ulong> _destroyedEntities = new HashSet<ulong>();
        private readonly Queue<ulong> _destroyedOrder = new Queue<ulong>();

        // own structure or a teammate's. the team lookup only when needed
        private static bool IsSelfOrTeammate(BasePlayer attacker, BaseCombatEntity target)
        {
            return attacker != null && target != null && IsSelfOrTeammate(attacker, target.OwnerID);
        }

        private static bool IsSelfOrTeammate(BasePlayer attacker, ulong ownerId)
        {
            if (attacker == null || ownerId == 0) return false;
            if (ownerId == attacker.userID) return true;
            ulong teamId = attacker.currentTeam;
            if (teamId == 0UL) return false;
            var team = RelationshipManager.ServerInstance?.FindTeam(teamId);
            return team != null && team.members != null && team.members.Contains(ownerId);
        }

        private static string GetBuildingGrade(BaseCombatEntity entity)
        {
            var bb = entity as BuildingBlock;
            if (bb == null) return "";
            switch (bb.grade)
            {
                case BuildingGrade.Enum.Twigs:   return "twig";
                case BuildingGrade.Enum.Wood:    return "wood";
                case BuildingGrade.Enum.Stone:   return "stone";
                case BuildingGrade.Enum.Metal:   return "metal";
                case BuildingGrade.Enum.TopTier: return "hqm";
                default:                         return bb.grade.ToString().ToLowerInvariant();
            }
        }

        private static PairKey EntityKey(BasePlayer attacker, BaseCombatEntity entity)
        {
            return new PairKey(attacker.userID, entity.net.ID.Value);
        }

        // Rust.DamageType as "explosion" etc., built once per value
        private static readonly string[] DamageNames = new string[64];

        private static string DamageName(Rust.DamageType type)
        {
            int i = (int)type;
            if (i < 0 || i >= DamageNames.Length) return type.ToString().ToLowerInvariant();
            return DamageNames[i] ?? (DamageNames[i] = type.ToString().ToLowerInvariant());
        }

        private void RecordEntityDamage(BasePlayer attacker, BaseCombatEntity target, HitInfo info, bool destroyed)
        {
            var key = EntityKey(attacker, target);

            EntityDamageState s;
            if (!_entityDamage.TryGetValue(key, out s))
            {
                ulong victimId = ResolveVictimOwner(target);
                s = new EntityDamageState
                {
                    Key = key,
                    AttackerId = attacker.UserIDString,
                    AttackerName = attacker.displayName,
                    EntityNetId = key.B,
                    EntityPrefab = target.ShortPrefabName ?? "unknown",
                    BuildingGrade = GetBuildingGrade(target),
                    Position = target.transform.position,
                    StartedAt = DateTime.UtcNow,
                    VictimOwnerId = victimId.ToString(),
                    VictimOwnerName = ResolveName(victimId),
                    SelfDamage = IsSelfOrTeammate(attacker, victimId)
                };
                _entityDamage[key] = s;
                SetKillHook(true);
            }
            _lastHitOn[s.EntityNetId] = s;

            s.LastHitAt = DateTime.UtcNow;
            s.HitCount++;
            var types = info?.damageTypes;
            s.TotalDamage += types != null ? types.Total() : 0f;
            Bump(s.DamageTypes, types != null ? DamageName(types.GetMajorityDamageType()) : "unknown");
            Bump(s.Weapons, WeaponPrefab(info) ?? "unknown");

            if (destroyed && MarkDestroyed(s.EntityNetId))
                EmitEntity(s, true);
        }

        // true = first time we see this net id destroyed, go ahead and emit.
        // false = the other hook (death or kill) was faster
        private bool MarkDestroyed(ulong entityNetId)
        {
            if (!_destroyedEntities.Add(entityNetId)) return false;
            _destroyedOrder.Enqueue(entityNetId);
            while (_destroyedOrder.Count > DestroyedDedupCap)
                _destroyedEntities.Remove(_destroyedOrder.Dequeue());
            return true;
        }

        private void FlushStaleEntityDamage()
        {
            if (_entityDamage.Count == 0) return;
            var cutoff = DateTime.UtcNow.AddSeconds(-_config.RaidAggregationSeconds);
            _staleKeys.Clear();
            foreach (var kv in _entityDamage)
                if (kv.Value.LastHitAt < cutoff) _staleKeys.Add(kv.Key);
            foreach (var key in _staleKeys)
            {
                EmitEntity(_entityDamage[key], false);
                DropEntityBucket(key);
            }
            _staleKeys.Clear();
        }

        // the bucket goes away without another event (destroyed was already sent)
        private void DropEntityBucket(PairKey key)
        {
            EntityDamageState s;
            if (!_entityDamage.TryGetValue(key, out s)) return;
            _entityDamage.Remove(key);
            EntityDamageState last;
            if (_lastHitOn.TryGetValue(s.EntityNetId, out last) && last == s)
                _lastHitOn.Remove(s.EntityNetId);
        }

        private void FlushAllEntityDamage()
        {
            foreach (var s in _entityDamage.Values) EmitEntity(s, false);
            _entityDamage.Clear();
            _lastHitOn.Clear();
        }

        private void EmitEntity(EntityDamageState s, bool destroyed)
        {
            // a few stray bullets on a stone wall during a gunfight are no raid.
            // damaged-only buckets without explosive or fire damage and under
            // 25 HP are dropped, they only flooded the log and pushed real raids
            // out of the per type retention limit
            if (!destroyed && s.TotalDamage < 25f
                && !s.DamageTypes.ContainsKey("explosion") && !s.DamageTypes.ContainsKey("heat"))
                return;

            EnqueueEvent(destroyed ? "entity_destroyed" : "entity_damaged", "raid",
                s.AttackerId, s.AttackerName, s.VictimOwnerId,
                new Dictionary<string, object>
                {
                    { "victim_owner_id", s.VictimOwnerId },
                    { "victim_owner_name", s.VictimOwnerName },
                    { "entity_prefab", s.EntityPrefab },
                    { "building_grade", s.BuildingGrade },
                    { "total_damage", Math.Round(s.TotalDamage, 1) },
                    { "hit_count", s.HitCount },
                    { "damage_types", s.DamageTypes },
                    { "weapons", s.Weapons },
                    { "duration_seconds", Math.Round((s.LastHitAt - s.StartedAt).TotalSeconds, 1) },
                    { "position", Pos(s.Position) },
                    { "self_damage", s.SelfDamage },
                    { "collapse", s.Collapse }
                });
        }

        // every second: close stale raid buckets and switch the on demand hooks
        // off again once nothing needs them. done here and not in the hooks, so
        // a busy fight doesn't flip them back and forth
        private void Housekeeping()
        {
            FlushStaleRaids();
            FlushStaleEntityDamage();
            if (_killHookOn && _entityDamage.Count == 0) SetKillHook(false);
            if (_itemAddHookOn && _boxes.Count == 0 && _pendingSplit == null) SetItemAddHook(false);
        }

        // sa.raidstatus: a quick look at what is open when something feels off
        [ConsoleCommand("sa.raidstatus")]
        private void CcRaidStatus(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !arg.IsAdmin) return;
            // ReplyWith keeps only the last call, so one block of text
            var sb = new StringBuilder();
            sb.AppendLine("Raid status:");
            sb.AppendLine($"  category enabled:    {_config.Categories.Raid}");
            sb.AppendLine($"  open raid buckets:   {_raids.Count}");
            sb.AppendLine($"  open entity buckets: {_entityDamage.Count}");
            sb.AppendLine($"  destroyed dedup:     {_destroyedEntities.Count} entries");
            sb.AppendLine($"  event buffer:        {_buffer.Count} pending ({_droppedEvents} dropped)");
            sb.AppendLine($"  flush in flight:     {_flushInFlight}");
            sb.AppendLine($"  hooks: kill {(_killHookOn ? "on" : "off")}, item add {(_itemAddHookOn ? "on" : "off")}, anticheat {(_acEnabled ? "on" : "off")}");
            if (_entityDamage.Count > 0)
            {
                sb.AppendLine("  recent entities:");
                foreach (var s in _entityDamage.Values.Take(5))
                    sb.AppendLine($"    {s.AttackerName} on {s.EntityPrefab} ({s.HitCount} hits, {s.TotalDamage:F0} dmg, victim {s.VictimOwnerName})");
            }
            arg.ReplyWith(sb.ToString().TrimEnd());
        }

        // sa.raidtest: a fake entity_destroyed past all filters. if it doesn't
        // reach the dashboard within a few seconds, the problem is http or the
        // backend, not the hooks
        [ConsoleCommand("sa.raidtest")]
        private void CcRaidTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !arg.IsAdmin) return;
            var attackerId = arg.Connection?.userid.ToString() ?? "76561198000000001";
            var attackerName = arg.Connection?.username ?? "SyntheticTest";

            EnqueueEvent("entity_destroyed", "raid", attackerId, attackerName, attackerId,
                new Dictionary<string, object>
                {
                    { "victim_owner_id", attackerId },
                    { "victim_owner_name", attackerName },
                    { "entity_prefab", "wall.external.high.stone" },
                    { "building_grade", "stone" },
                    { "total_damage", 500.0 },
                    { "hit_count", 1 },
                    { "damage_types", new Dictionary<string, int> { { "explosion", 1 } } },
                    { "weapons", new Dictionary<string, int> { { "ammo.rocket.basic", 1 } } },
                    { "duration_seconds", 0.0 },
                    { "position", new Dictionary<string, object> { { "x", 0.0 }, { "y", 0.0 }, { "z", 0.0 } } },
                    { "synthetic", true }
                });
            FlushBuffer(false);
            arg.ReplyWith("Synthetic raid event queued and sent");
            Puts("sa.raidtest fired, check the dashboard within 5 s");
        }

        #endregion

        #region Transport

        // backend down for a long time: the oldest events go, instead of the
        // buffer growing without limit
        private const int MaxBufferedEvents = 10000;

        private readonly List<QueuedEvent> _buffer = new List<QueuedEvent>();
        private int _droppedEvents;
        private DateTime _droppedWarnAt = DateTime.MinValue;
        private bool _flushInFlight;
        private int _consecutiveFlushFailures;

        private void EnqueueEvent(string eventType, string category, string steamId, string username, string targetId,
            Dictionary<string, object> data)
        {
            // without server code and secret nothing would ever send it
            if (!_configured) return;

            data = data ?? new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(username) && !data.ContainsKey("username"))
                data["username"] = username;

            if (_buffer.Count >= MaxBufferedEvents)
            {
                int drop = MaxBufferedEvents / 10;
                _buffer.RemoveRange(0, drop);
                _droppedEvents += drop;
                if ((DateTime.UtcNow - _droppedWarnAt).TotalSeconds > 60)
                {
                    _droppedWarnAt = DateTime.UtcNow;
                    PrintWarning($"Event buffer full ({MaxBufferedEvents}), dropped the oldest events ({_droppedEvents} so far)");
                }
            }

            _buffer.Add(new QueuedEvent
            {
                At = Iso(DateTime.UtcNow),
                Type = eventType,
                Category = category,
                SteamId = steamId,
                TargetId = targetId,
                Data = data
            });
        }

        // force (unload, shutdown): send everything that is left, also while a
        // regular flush is still out
        private void FlushBuffer(bool force)
        {
            if (_flushInFlight && !force) return;
            do
            {
                if (_buffer.Count == 0) return;
                int take = Math.Min(_buffer.Count, _config.FlushMaxBatch);
                var batch = _buffer.GetRange(0, take);
                _buffer.RemoveRange(0, take);
                SendBatch(batch);
            } while (force);
        }

        private void SendBatch(List<QueuedEvent> batch)
        {
            string body = JsonConvert.SerializeObject(new Dictionary<string, object> { { "events", batch } });
            _flushInFlight = true;
            Post("/ingest", body, 15f, (code, _) =>
            {
                _flushInFlight = false;
                if (code >= 200 && code < 300)
                {
                    _consecutiveFlushFailures = 0;
                    return;
                }

                _consecutiveFlushFailures++;
                if (_buffer.Count + batch.Count <= MaxBufferedEvents)
                {
                    _buffer.InsertRange(0, batch);
                }
                else
                {
                    _droppedEvents += batch.Count;
                    if (_consecutiveFlushFailures <= 3)
                        PrintWarning($"Buffer overflow, dropping {batch.Count} events");
                }
                if (_consecutiveFlushFailures <= 3 || _consecutiveFlushFailures % 30 == 0)
                    PrintWarning($"Ingest failed: HTTP {code}, {batch.Count} events queued again (fails: {_consecutiveFlushFailures})");
            });
        }

        private void Post(string path, string body, float timeout, Action<int, string> done)
        {
            Send(RequestMethod.POST, path, body, timeout, done);
        }

        // signs and sends, and makes sure the callback runs exactly once: also
        // when Enqueue throws or oxide never answers (both seen in the wild).
        // the in-flight flags rely on that
        private void Send(RequestMethod method, string path, string body, float timeout, Action<int, string> done)
        {
            bool answered = false;
            Action<int, string> finish = (code, response) =>
            {
                if (answered) return;
                answered = true;
                try { done?.Invoke(code, response); }
                catch (Exception ex) { WarnOnce("answer " + path, $"Handling the answer from {path} failed: {ex}"); }
            };

            if (!_configured || string.IsNullOrEmpty(_config.ApiBaseUrl))
            {
                finish(0, null);
                return;
            }

            body = body ?? "";
            string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var headers = new Dictionary<string, string>();
            if (method == RequestMethod.POST) headers["Content-Type"] = "application/json";
            headers["X-SurvivalAdmins-Timestamp"] = timestamp;
            headers["X-SurvivalAdmins-Server"] = _config.ServerCode;
            headers["X-SurvivalAdmins-Signature"] = Sign(_config.SharedSecret, timestamp, _config.ServerCode, body);
            headers["X-SurvivalAdmins-Plugin-Version"] = Version.ToString();

            try
            {
                webrequest.Enqueue(Url(path), body, (code, response) => finish(code, response), this, method, headers, timeout);
            }
            catch (Exception ex)
            {
                finish(0, null);
                WarnOnce("enqueue", $"Could not queue the request to {path}: {ex.Message}");
            }
            timer.Once(timeout + 5f, () => finish(0, null));
        }

        // HMAC-SHA256 over the UTF-8 bytes of timestamp + server code + body
        private static string Sign(string secret, string timestamp, string serverCode, string body)
        {
            string head = timestamp + serverCode;
            int headLen = Encoding.UTF8.GetByteCount(head);
            var bytes = new byte[headLen + Encoding.UTF8.GetByteCount(body)];
            Encoding.UTF8.GetBytes(head, 0, head.Length, bytes, 0);
            Encoding.UTF8.GetBytes(body, 0, body.Length, bytes, headLen);
            using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret)))
            {
                var hash = h.ComputeHash(bytes);
                var hex = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        // the same warning at most once a minute
        private readonly Dictionary<string, float> _warnedAt = new Dictionary<string, float>();

        private void WarnOnce(string key, string message)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            float last;
            if (_warnedAt.TryGetValue(key, out last) && now - last < 60f) return;
            _warnedAt[key] = now;
            PrintWarning(message);
        }

        #endregion

        #region Admin list + map info

        // owners and moderators are checked every 15 s and only sent when
        // something changed (and every 10 min regardless)
        private string _lastAdminSignature; // null = not synced yet
        private DateTime _lastAdminSyncUtc = DateTime.MinValue;

        private void SyncAdminList(bool force)
        {
            var admins = new List<Dictionary<string, string>>();
            var sig = new StringBuilder();
            try
            {
                foreach (var owner in ServerUsers.GetAll(ServerUsers.UserGroup.Owner))
                    AddAdminEntry(admins, sig, owner, "owner");
                foreach (var mod in ServerUsers.GetAll(ServerUsers.UserGroup.Moderator))
                    AddAdminEntry(admins, sig, mod, "moderator");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not read the admin list: {ex.Message}");
                return;
            }

            string signature = sig.ToString();
            bool changed = signature != _lastAdminSignature;
            bool stale = (DateTime.UtcNow - _lastAdminSyncUtc).TotalMinutes >= 10;
            if (!force && !changed && !stale) return;

            _lastAdminSignature = signature;
            _lastAdminSyncUtc = DateTime.UtcNow;
            bool logIt = force || changed;

            Post("/admin-list", JsonConvert.SerializeObject(new Dictionary<string, object> { { "admins", admins } }), 10f, (code, _) =>
            {
                if (code < 200 || code >= 300)
                {
                    // forget the signature so the next tick tries again
                    _lastAdminSignature = null;
                    PrintWarning($"Admin list sync failed: HTTP {code}");
                }
                else if (logIt)
                {
                    Puts($"Synced {admins.Count} admins.");
                }
            });
        }

        private void AddAdminEntry(List<Dictionary<string, string>> list, StringBuilder sig, ServerUsers.User u, string role)
        {
            if (u == null) return;
            string name = ResolveName(u.steamid);
            if (string.IsNullOrEmpty(name)) name = u.username ?? "";
            list.Add(new Dictionary<string, string>
            {
                { "steam_id", u.steamid.ToString() },
                { "role", role },
                { "username", name }
            });
            sig.Append(role).Append(':').Append(u.steamid).Append(':').Append(name).Append(';');
        }

        private void SyncMapInfo()
        {
            string seed = World.Seed.ToString();
            int size = (int)World.Size;
            var payload = new Dictionary<string, object> { { "seed", seed }, { "size", size } };
            Post("/map-info", JsonConvert.SerializeObject(payload), 10f, (code, _) =>
            {
                if (code < 200 || code >= 300) PrintWarning($"Map info sync failed: HTTP {code}");
                else Puts($"Map info synced (seed {seed}, size {size}).");
            });
        }

        #endregion

        #region Map render + upload

        // our own map picture from the terrain data (height, splat, biome,
        // topology, water and a cheap hillshade), because rustmaps doesn't do
        // maps under 6000 m. spread over frames with a time budget per frame.
        // the last successful upload is remembered per save file in
        // data/SurvivalAdminsMap.json, so only a new save (wipe), another
        // resolution or another server_code renders again. sa.rendermap forces it

        private const string MapDataFile = "SurvivalAdminsMap";
        private bool _mapRenderRunning;

        private string MapFingerprint()
        {
            return ComputeWipeId() + ":" + Mathf.Clamp(_config.MapRenderResolution, 256, 8192) + ":" + _config.ServerCode;
        }

        private void ScheduleMapRender()
        {
            if (!_config.MapRenderEnabled) return;
            // a moment for the terrain to be fully there
            timer.Once(5f, () => StartMapRender(false));
        }

        // server console / rcon only
        [ConsoleCommand("sa.rendermap")]
        private void CcRenderMap(ConsoleSystem.Arg arg)
        {
            if (arg?.Connection != null) return;
            Puts("Map render requested by hand.");
            StartMapRender(true);
        }

        private void StartMapRender(bool force)
        {
            if (!force)
            {
                MapUploadMark mark = null;
                try { mark = Interface.Oxide.DataFileSystem.ReadObject<MapUploadMark>(MapDataFile); }
                catch { }
                if (mark != null && mark.Map == MapFingerprint())
                {
                    Puts("The map image for this save is already on the dashboard, no render. (sa.rendermap forces one)");
                    return;
                }
            }
            if (_mapRenderRunning)
            {
                Puts("A map render is already running.");
                return;
            }
            if (TerrainMeta.HeightMap == null)
            {
                PrintWarning("Terrain is not ready, skipping the map render.");
                return;
            }
            _mapRenderRunning = true;
            try
            {
                ServerMgr.Instance.StartCoroutine(RenderMapCoroutine());
            }
            catch (Exception ex)
            {
                _mapRenderRunning = false;
                PrintWarning($"Could not start the map render: {ex.Message}");
            }
        }

        private IEnumerator RenderMapCoroutine()
        {
            int res = Mathf.Clamp(_config.MapRenderResolution, 256, 8192);
            float budgetMs = Mathf.Clamp(_config.MapRenderMsPerFrame, 1f, 50f);
            long budgetTicks = (long)(budgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            float worldSize = TerrainMeta.Size.x;

            Puts($"Rendering the map, {res}x{res} (world {worldSize:0} m)...");

            Texture2D tex;
            try
            {
                tex = new Texture2D(res, res, TextureFormat.RGB24, false);
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not create the map texture: {ex.Message}");
                _mapRenderRunning = false;
                yield break;
            }

            // one row at a time instead of the whole picture as one array
            // (37 MB of garbage at 3072 px)
            var row = new Color32[res];
            var t0 = DateTime.UtcNow;
            var frame = System.Diagnostics.Stopwatch.StartNew();

            for (int py = 0; py < res; py++)
            {
                // flip z so north (max z) ends up at the top
                float fz = 0.5f - (py / (float)(res - 1));
                float worldZ = fz * worldSize;

                for (int px = 0; px < res; px++)
                {
                    float fx = (px / (float)(res - 1)) - 0.5f;
                    float worldX = fx * worldSize;

                    Color32 c;
                    try { c = SampleTerrain(worldX, worldZ); }
                    catch { c = new Color32(20, 20, 24, 255); }
                    row[px] = c;

                    // a full row can already take several ms, so check every 256 px
                    if ((px & 255) == 255 && frame.ElapsedTicks >= budgetTicks)
                    {
                        yield return null;
                        if (_unloading)
                        {
                            try { UnityEngine.Object.Destroy(tex); } catch { }
                            _mapRenderRunning = false;
                            yield break;
                        }
                        frame.Reset();
                        frame.Start();
                    }
                }

                // the texture starts bottom left, our py = 0 is the top row
                try
                {
                    tex.SetPixels32(0, res - 1 - py, res, 1, row);
                }
                catch (Exception ex)
                {
                    PrintWarning($"Could not write map row {py}: {ex.Message}");
                    try { UnityEngine.Object.Destroy(tex); } catch { }
                    _mapRenderRunning = false;
                    yield break;
                }
            }

            byte[] png = null;
            try
            {
                tex.Apply(false, false);
                png = tex.EncodeToPNG();
            }
            catch (Exception ex)
            {
                PrintWarning($"Encoding the map failed: {ex.Message}");
            }
            try { UnityEngine.Object.Destroy(tex); } catch { }

            if (png == null || png.Length == 0)
            {
                PrintWarning("The map render produced no image.");
                _mapRenderRunning = false;
                yield break;
            }

            Puts($"Map rendered in {(DateTime.UtcNow - t0).TotalSeconds:0.0}s ({png.Length / 1024}KB), uploading...");
            UploadMapPng(png);
            _mapRenderRunning = false;
        }

        private Color32 SampleTerrain(float worldX, float worldZ)
        {
            var pos = new Vector3(worldX, 0f, worldZ);

            float ground = TerrainMeta.HeightMap.GetHeight(pos);
            float water = TerrainMeta.WaterMap != null ? TerrainMeta.WaterMap.GetHeight(pos) : 0f;

            // water: shallow teal, deep dark blue
            float seaLevel = 0f;
            bool isOcean = ground < seaLevel - 0.2f && water < ground + 0.5f;
            if (water > ground + 0.5f || isOcean)
            {
                float surf = isOcean ? seaLevel : water;
                float depth = Mathf.Clamp01((surf - ground) / 40f);
                return new Color32((byte)Mathf.Lerp(46, 12, depth), (byte)Mathf.Lerp(120, 34, depth), (byte)Mathf.Lerp(150, 78, depth), 255);
            }

            Color col = ApplyBiomeTint(pos, SplatColour(pos));

            // roads, rails and rivers from the topology
            int topo = 0;
            try { topo = TerrainMeta.TopologyMap.GetTopology(pos); } catch { }
            if ((topo & (int)TerrainTopology.Enum.Road) != 0 || (topo & (int)TerrainTopology.Enum.Rail) != 0)
                col = Color.Lerp(col, new Color(0.30f, 0.28f, 0.26f), 0.7f);
            else if ((topo & (int)TerrainTopology.Enum.River) != 0)
                col = Color.Lerp(col, new Color(0.18f, 0.47f, 0.59f), 0.6f);

            // simple hillshade from the slope, light from the north west
            const float e = 4f;
            float hx = TerrainMeta.HeightMap.GetHeight(new Vector3(worldX + e, 0f, worldZ)) -
                       TerrainMeta.HeightMap.GetHeight(new Vector3(worldX - e, 0f, worldZ));
            float hz = TerrainMeta.HeightMap.GetHeight(new Vector3(worldX, 0f, worldZ + e)) -
                       TerrainMeta.HeightMap.GetHeight(new Vector3(worldX, 0f, worldZ - e));
            float shade = Mathf.Clamp((-hx + hz) / (e * 4f), -0.4f, 0.4f);
            col.r = Mathf.Clamp01(col.r + shade * 0.5f);
            col.g = Mathf.Clamp01(col.g + shade * 0.5f);
            col.b = Mathf.Clamp01(col.b + shade * 0.5f);
            return col;
        }

        private Color SplatColour(Vector3 pos)
        {
            int splat = 0;
            try { splat = TerrainMeta.SplatMap.GetSplatMaxType(pos); } catch { }

            if ((splat & (int)TerrainSplat.Enum.Sand) != 0)   return new Color(0.83f, 0.76f, 0.55f);
            if ((splat & (int)TerrainSplat.Enum.Rock) != 0)   return new Color(0.45f, 0.43f, 0.40f);
            if ((splat & (int)TerrainSplat.Enum.Gravel) != 0) return new Color(0.40f, 0.38f, 0.35f);
            if ((splat & (int)TerrainSplat.Enum.Stones) != 0) return new Color(0.48f, 0.46f, 0.42f);
            if ((splat & (int)TerrainSplat.Enum.Dirt) != 0)   return new Color(0.42f, 0.34f, 0.23f);
            if ((splat & (int)TerrainSplat.Enum.Snow) != 0)   return new Color(0.90f, 0.92f, 0.95f);
            if ((splat & (int)TerrainSplat.Enum.Forest) != 0) return new Color(0.20f, 0.36f, 0.16f);
            if ((splat & (int)TerrainSplat.Enum.Grass) != 0)  return new Color(0.35f, 0.48f, 0.22f);
            return new Color(0.35f, 0.44f, 0.24f);
        }

        private Color ApplyBiomeTint(Vector3 pos, Color c)
        {
            int biome = 0;
            try { biome = TerrainMeta.BiomeMap.GetBiomeMaxType(pos); } catch { }

            if ((biome & (int)TerrainBiome.Enum.Arctic) != 0) return Color.Lerp(c, new Color(0.92f, 0.94f, 0.97f), 0.55f);
            if ((biome & (int)TerrainBiome.Enum.Tundra) != 0) return Color.Lerp(c, new Color(0.55f, 0.60f, 0.45f), 0.35f);
            if ((biome & (int)TerrainBiome.Enum.Arid) != 0)   return Color.Lerp(c, new Color(0.80f, 0.70f, 0.42f), 0.35f);
            return c; // temperate stays as it is
        }

        private void UploadMapPng(byte[] png)
        {
            string b64;
            try { b64 = Convert.ToBase64String(png); }
            catch (Exception ex)
            {
                PrintWarning($"Base64 encoding the map failed: {ex.Message}");
                return;
            }

            // the same json JsonConvert would write, built in one go: base64 needs
            // no escaping, and the serializer would copy a 10+ MB string a few
            // times on its way through
            string payload = string.Concat(
                "{\"png_base64\":\"", b64,
                "\",\"seed\":\"", World.Seed.ToString(),
                "\",\"size\":", ((int)World.Size).ToString(),
                ",\"resolution\":", Mathf.Clamp(_config.MapRenderResolution, 256, 8192).ToString(),
                "}");
            b64 = null;
            string fingerprint = MapFingerprint();

            Post("/map-upload", payload, 30f, (code, resp) =>
            {
                if (code < 200 || code >= 300)
                {
                    PrintWarning($"Map upload failed: HTTP {code} {resp}");
                    return;
                }
                Puts("Map image uploaded to the dashboard.");
                try { Interface.Oxide.DataFileSystem.WriteObject(MapDataFile, new MapUploadMark { Map = fingerprint }); }
                catch (Exception ex) { PrintWarning($"Could not save the map mark: {ex.Message}"); }
            });
        }

        #endregion

        #region Wipe detection

        // the map fingerprint (seed, size, creation time of the save file) is kept
        // in data/SurvivalAdminsWipe.json. on boot it is compared with the live
        // values, a mismatch means the server was wiped while we were offline.
        // server_wipe goes out once, then the new values become the baseline
        private const string WipeDataFile = "SurvivalAdminsWipe";
        private bool _newSaveThisBoot;
        // save creation time of the current wipe as first recorded. on a fresh map
        // Rust has it with fractions of a second, after a restart it is read back
        // from the save file in whole seconds, so the raw value changes on the
        // first restart after every wipe. starter kit and map mark use this one
        private DateTime _wipeSaveTime;

        // same wipe if the save times are less than 10 min apart (a real wipe
        // also changes the seed, or is days later)
        private static bool SameSaveTime(DateTime a, DateTime b)
        {
            return Math.Abs((a.ToUniversalTime() - b.ToUniversalTime()).TotalMinutes) < 10;
        }

        // fires during startup on a fresh save, before OnServerInitialized
        private void OnNewSave(string filename)
        {
            _newSaveThisBoot = true;
            Puts("OnNewSave fired, fresh map this boot.");
        }

        private void CheckWipe()
        {
            try
            {
                uint seed = World.Seed;
                uint size = World.Size;
                DateTime saveCreated = SaveRestore.SaveCreatedTime;
                _wipeSaveTime = saveCreated;

                WipeFingerprint stored = null;
                try { stored = Interface.Oxide.DataFileSystem.ReadObject<WipeFingerprint>(WipeDataFile); }
                catch { }

                // a missing file comes back as a default object: no baseline yet
                bool hasStored = stored != null && stored.SaveCreatedUtc != default(DateTime);
                var current = new WipeFingerprint { Seed = seed, Size = size, SaveCreatedUtc = saveCreated };

                if (!hasStored)
                {
                    Interface.Oxide.DataFileSystem.WriteObject(WipeDataFile, current);
                    // a fresh install that happens to land on a wipe boot still reports it
                    if (_newSaveThisBoot) SendWipeEvent("map", seed, size, null, true);
                    else Puts($"Wipe baseline recorded (seed {seed}, size {size}).");
                    return;
                }

                bool seedChanged = stored.Seed != seed;
                bool sizeChanged = stored.Size != size;
                bool saveChanged = !SameSaveTime(stored.SaveCreatedUtc, saveCreated);
                if (!seedChanged && !sizeChanged && !saveChanged && !_newSaveThisBoot)
                {
                    _wipeSaveTime = stored.SaveCreatedUtc;   // keep the first recorded value
                    return;
                }

                SendWipeEvent(seedChanged ? "map_seed" : "map", seed, size, stored, _newSaveThisBoot);
                // new baseline, so the next reload doesn't report the same wipe
                Interface.Oxide.DataFileSystem.WriteObject(WipeDataFile, current);
            }
            catch (Exception ex)
            {
                PrintWarning($"Wipe check failed, carrying on: {ex.Message}");
            }
        }

        private void SendWipeEvent(string wipeType, uint seed, uint size, WipeFingerprint prev, bool fromNewSaveHook)
        {
            var data = new Dictionary<string, object>
            {
                { "wipe_type", wipeType },
                { "seed", seed.ToString() },
                { "size", (int)size },
                { "save_created_at", Iso(SaveRestore.SaveCreatedTime.ToUniversalTime()) },
                { "on_new_save_hook", fromNewSaveHook }
            };
            if (prev != null)
            {
                data["previous_seed"] = prev.Seed.ToString();
                data["previous_size"] = (int)prev.Size;
                data["previous_save_created_at"] = Iso(prev.SaveCreatedUtc.ToUniversalTime());
            }

            EnqueueEvent("server_wipe", "server", null, null, null, data);
            Puts($"Wipe detected (type {wipeType}, seed {seed}, size {size}), event queued.");
            // right away instead of waiting for the next flush
            try { FlushBuffer(false); }
            catch { /* the flush timer sends it */ }
        }

        #endregion

        #region Starter kit (PRO)

        // config comes with every command poll. every player gets the kit once per
        // wipe, after his first spawn. who got it is kept in
        // data/SurvivalAdminsKitGranted.json under the current wipe id and starts
        // over by itself on a new wipe
        private const string KitDataFile = "SurvivalAdminsKitGranted";
        private StarterKitConfig _kitConfig;
        private string _currentWipeId = "";
        private readonly HashSet<ulong> _kitGranted = new HashSet<ulong>();
        // waiting for the delayed grant, so respawn and wake up don't stack timers
        private readonly HashSet<ulong> _kitScheduled = new HashSet<ulong>();

        // seed:size:save ticks. a change means everyone can get the kit again
        private string ComputeWipeId()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}",
                World.Seed, World.Size,
                (_wipeSaveTime != default(DateTime) ? _wipeSaveTime : SaveRestore.SaveCreatedTime).ToUniversalTime().Ticks);
        }

        private void LoadKitGranted()
        {
            try
            {
                _currentWipeId = ComputeWipeId();
                KitGrantedFile stored = null;
                try { stored = Interface.Oxide.DataFileSystem.ReadObject<KitGrantedFile>(KitDataFile); }
                catch { }

                _kitGranted.Clear();
                if (stored == null || stored.WipeId != _currentWipeId)
                {
                    SaveKitGranted();
                    Puts("Starter kit grants reset for a new wipe.");
                    return;
                }
                LoadIds(_kitGranted, stored.Granted);
                Puts($"Loaded {_kitGranted.Count} starter kit grant(s) for this wipe.");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the starter kit list: {ex.Message}");
            }
        }

        private void SaveKitGranted()
        {
            try { Interface.Oxide.DataFileSystem.WriteObject(KitDataFile, new KitGrantedFile { WipeId = _currentWipeId, Granted = IdStrings(_kitGranted) }); }
            catch (Exception ex) { PrintWarning($"Could not save the starter kit list: {ex.Message}"); }
        }

        // still 2 s later: the respawn hooks fire before the default loadout is
        // written, and items added right then vanish again
        private void ScheduleStarterKit(BasePlayer player)
        {
            if (player == null || _kitConfig == null || !_kitConfig.Enabled) return;
            if (_kitGranted.Contains(player.userID) || !_kitScheduled.Add(player.userID)) return;

            var pid = player.userID;
            timer.Once(2.0f, () =>
            {
                _kitScheduled.Remove(pid);
                var p = BasePlayer.FindByID(pid);
                if (p != null && p.IsConnected && !p.IsDead() && !p.IsSleeping()) TryGrantStarterKit(p);
            });
        }

        // the config may arrive after players joined this boot
        private void GrantKitToOnline()
        {
            if (_kitConfig == null || !_kitConfig.Enabled) return;
            foreach (var p in BasePlayer.activePlayerList)
                if (p != null) TryGrantStarterKit(p);
        }

        private void TryGrantStarterKit(BasePlayer player)
        {
            // cheapest checks first, this runs for everyone online on every poll
            if (player == null || _kitConfig == null || !_kitConfig.Enabled) return;
            if (_kitGranted.Contains(player.userID)) return;
            if (_kitConfig.Items == null || _kitConfig.Items.Count == 0) return;
            // dead = on the respawn screen, sleeping = the inventory may be rebuilt
            // on wake up. the respawn and wake hooks come back for them
            if (!player.IsConnected || player.IsDead() || player.IsSleeping()) return;

            int given = 0;
            foreach (var ki in _kitConfig.Items)
            {
                if (ki == null || string.IsNullOrEmpty(ki.Shortname)) continue;
                var def = ItemManager.FindItemDefinition(ki.Shortname);
                if (def == null)
                {
                    PrintWarning($"Starter kit item not found: {ki.Shortname}");
                    continue;
                }
                var item = ItemManager.Create(def, ki.Amount > 0 ? ki.Amount : 1, ki.Skin);
                if (item == null) continue;

                // main, then belt, then at his feet
                if (!item.MoveToContainer(player.inventory.containerMain) && !item.MoveToContainer(player.inventory.containerBelt))
                    item.Drop(player.GetDropPosition(), player.GetDropVelocity());
                given++;
            }

            // marked even if nothing resolved, so a broken kit isn't retried on
            // every poll for everyone online
            _kitGranted.Add(player.userID);
            SaveKitGranted();

            if (given > 0)
                player.ChatMessage("<color=#a78bfa>[SurvivalAdmins]</color> You have received your <color=#4ade80>Starter-Kit</color>. Good luck!");
        }

        #endregion

        #region Commands from the dashboard

        private bool _commandPollInFlight;

        // the last poll answer. the same text without commands in it means
        // nothing changed, no need to parse it again
        private string _lastPollBody;
        private bool _lastPollHadCommands;

        // commands we already ran, with the time and how they ended. if the
        // confirmation gets lost the backend sends them again, then they are
        // only confirmed, not run twice
        private struct DoneCommand
        {
            public DateTime At;
            public bool Failed;
        }

        private readonly Dictionary<string, DoneCommand> _doneCommands = new Dictionary<string, DoneCommand>();

        private enum CmdResult { Done, Failed, Waiting }

        // commands that threw: id, attempts. they stay pending and are tried
        // again on the next poll, after the third failure they are given up
        private readonly Dictionary<string, int> _failedCommands = new Dictionary<string, int>();
        private const int MaxCommandAttempts = 3;

        private void PollPendingCommands()
        {
            if (_commandPollInFlight) return;
            _commandPollInFlight = true;
            Send(RequestMethod.GET, "/pending-commands", "", 5f, (code, response) =>
            {
                _commandPollInFlight = false;
                if (code < 200 || code >= 300)
                {
                    if (code != 0) PrintWarning($"Command poll failed: HTTP {code}");
                    return;
                }
                if (string.IsNullOrEmpty(response)) return;

                // every 2 s, and almost always the same text. an answer with
                // commands is always parsed: a hard warn stays in it until it's
                // acknowledged and has to show again after a reconnect
                if (!_lastPollHadCommands && response == _lastPollBody)
                {
                    GrantKitToOnline();
                    return;
                }

                PendingCommandsResponse data;
                try { data = JsonConvert.DeserializeObject<PendingCommandsResponse>(response); }
                catch (Exception ex)
                {
                    PrintWarning($"Could not read the command poll: {ex.Message}");
                    return;
                }
                _lastPollBody = response;
                _lastPollHadCommands = data?.Commands != null && data.Commands.Count > 0;
                if (data == null) return;

                _welcomeConfig = data.Welcome;
                _discordGate = data.DiscordGate;
                CheckForPluginUpdate(data.LatestPluginVersion);
                // PRO, and a backend that knows the anticheat category
                SetAnticheat(data.Anticheat && _config.Categories.Anticheat);
                SetOriginItems(_config.Categories.Loot ? data.OriginItems : null);
                _kitConfig = data.StarterKit;
                GrantKitToOnline();

                if (_lastPollHadCommands) RunCommands(data.Commands);
            });
        }

        private void RunCommands(List<PendingCommand> commands)
        {
            var done = new List<string>();
            var failed = new List<string>();
            foreach (var cmd in commands)
            {
                if (cmd == null) continue;
                DoneCommand before;
                if (cmd.Id != null && _doneCommands.TryGetValue(cmd.Id, out before))
                {
                    (before.Failed ? failed : done).Add(cmd.Id);
                    continue;
                }

                CmdResult result;
                try
                {
                    result = ExecuteCommand(cmd);
                }
                catch (Exception ex)
                {
                    // the rest of the batch still runs and gets confirmed, so
                    // nothing else is repeated. this one is retried a few times
                    int attempts;
                    _failedCommands.TryGetValue(cmd.Id ?? "", out attempts);
                    attempts++;
                    bool givenUp = attempts >= MaxCommandAttempts;
                    if (givenUp) _failedCommands.Remove(cmd.Id ?? "");
                    else _failedCommands[cmd.Id ?? ""] = attempts;
                    PrintWarning($"Command {cmd.Command} ({cmd.Id}) failed, attempt {attempts} of {MaxCommandAttempts}" +
                                 (givenUp ? ", given up" : "") + $": {ex.Message}");
                    result = givenUp ? CmdResult.Failed : CmdResult.Waiting;
                }
                if (result == CmdResult.Done) done.Add(cmd.Id);
                else if (result == CmdResult.Failed) failed.Add(cmd.Id);
            }
            ConfirmCommands(done, null);
            ConfirmCommands(failed, null, true);
        }

        // failed: the dashboard shows the command as failed instead of done
        private void ConfirmCommands(List<string> ids, string label, bool failed = false)
        {
            if (ids.Count == 0) return;
            var now = DateTime.UtcNow;
            foreach (var id in ids)
            {
                if (id == null) continue;
                _doneCommands[id] = new DoneCommand { At = now, Failed = failed };
                _failedCommands.Remove(id);
            }
            if (_doneCommands.Count > 200)
            {
                var cutoff = now.AddMinutes(-15);
                foreach (var k in _doneCommands.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                    _doneCommands.Remove(k);
            }

            string what = (label ?? $"{ids.Count} command(s)") + (failed ? " (status failed)" : "");
            string payload = JsonConvert.SerializeObject(new Dictionary<string, object>
            {
                { "command_ids", ids },
                { "status", failed ? "failed" : "done" }
            });
            Post("/command-result", payload, 5f, (code, _) =>
            {
                if (code >= 200 && code < 300) Puts($"Confirmed {what}");
                else PrintWarning($"Confirming {what} failed: HTTP {code}");
            });
        }

        // Done / Failed: confirm it now. Waiting: a hard warn or a welcome test
        // confirms from its button, a hard warn for someone who is offline
        // waits until he is back
        private CmdResult ExecuteCommand(PendingCommand cmd)
        {
            ulong target;
            bool hasTarget = ulong.TryParse(cmd.Target, out target);
            var online = hasTarget ? BasePlayer.FindByID(target) : null;
            if (online != null && !online.IsConnected) online = null;
            string reason = cmd.Reason;

            switch (cmd.Command)
            {
                case "kick":
                    if (!hasTarget) return Invalid(cmd);
                    if (online == null)
                    {
                        Puts($"Kick target {cmd.Target} is not online, skipped");
                        return CmdResult.Done;
                    }
                    reason = string.IsNullOrEmpty(reason) ? "Kicked by admin" : reason;
                    online.Kick(reason);
                    Puts($"Kicked {online.displayName} ({cmd.Target}): {reason}");
                    return CmdResult.Done;

                case "ban":
                    if (!hasTarget) return Invalid(cmd);
                    reason = string.IsNullOrEmpty(reason) ? "Banned by admin" : reason;
                    online?.Kick(reason);
                    _suppressBanReport.Add(target);
                    try
                    {
                        // a time ban carries its end, so rust lets the player back
                        // in by itself. -1 = permanent. the backend also sends an
                        // unban when it ends, in case this server was down then
                        long expiry = cmd.Duration > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + cmd.Duration : -1L;
                        ServerUsers.Set(target, ServerUsers.UserGroup.Banned, cmd.TargetName ?? "", reason, expiry);
                        ServerUsers.Save();
                    }
                    finally
                    {
                        _suppressBanReport.Remove(target);
                    }
                    Puts($"Banned {cmd.Target} ({reason}, duration {cmd.Duration}s)");
                    return CmdResult.Done;

                case "unban":
                    if (!hasTarget) return Invalid(cmd);
                    RemoveServerUser(target);
                    Puts($"Unbanned {cmd.Target}");
                    return CmdResult.Done;

                case "grant_moderator":
                case "grant_owner":
                    if (hasTarget) GrantRole(target, cmd.Command == "grant_owner", cmd.TargetName);
                    SyncAdminList(true);
                    return CmdResult.Done;

                case "remove_admin":
                    if (hasTarget) RemoveRole(target);
                    SyncAdminList(true);
                    return CmdResult.Done;

                case "inspect_container":
                    InspectContainer(cmd);
                    return CmdResult.Done;

                case "locate_item":
                    LocateItem(cmd);
                    return CmdResult.Done;

                case "inspect_player":
                    InspectPlayer(cmd);
                    return CmdResult.Done;

                case "give_item":
                    return GiveItemTo(cmd);

                case "global_warn":
                    ShowGlobalWarnBanner(reason ?? "Warning");
                    Puts($"Global warning sent: {reason}");
                    return CmdResult.Done;

                case "soft_warn":
                    if (online == null)
                    {
                        if (hasTarget) Puts($"Soft warn target {cmd.Target} is not online, skipped");
                        return CmdResult.Done;
                    }
                    ShowSoftWarnBanner(online, reason ?? "Warning");
                    Puts($"Soft warn sent to {online.displayName}");
                    return CmdResult.Done;

                case "hard_warn":
                    if (!hasTarget) return Invalid(cmd);
                    // offline: stays pending, the next poll after he is back shows it
                    if (online == null) return CmdResult.Waiting;
                    string shown;
                    if (_hardWarnCommandIds.TryGetValue(online.userID, out shown) && shown == cmd.Id) return CmdResult.Waiting;
                    ShowHardWarnModal(online, reason ?? "Warning", cmd.Id);
                    return CmdResult.Waiting;

                case "chat_mute":
                    if (!hasTarget) return Invalid(cmd);
                    _activeMutes[target] = new MuteEntry
                    {
                        Reason = reason ?? "",
                        ExpiresAtUtc = cmd.Duration > 0 ? (DateTime?)DateTime.UtcNow.AddSeconds(cmd.Duration) : null
                    };
                    SaveMutes();
                    if (online != null) SendMuteNotice(online, "applied");
                    Puts($"Chat muted {cmd.Target} ({cmd.Duration}s, reason: {reason})");
                    return CmdResult.Done;

                case "chat_unmute":
                    if (!hasTarget) return Invalid(cmd);
                    bool wasMuted = _activeMutes.Remove(target);
                    if (wasMuted) SaveMutes();
                    if (online != null) SendUnmuteNotice(online);
                    Puts($"Chat unmuted {cmd.Target} (was muted: {wasMuted})");
                    return CmdResult.Done;

                case "welcome_test":
                    if (!hasTarget) return Invalid(cmd);
                    if (online == null)
                    {
                        Puts($"Welcome test target {cmd.Target} is not online, skipped");
                        return CmdResult.Done;
                    }
                    string testId;
                    if (_welcomeActive.Contains(online.userID) && _welcomeTestIds.TryGetValue(online.userID, out testId) && testId == cmd.Id)
                        return CmdResult.Waiting;
                    // the cached config, or a stand-in if no poll delivered one yet
                    ShowWelcomeScreen(online, _welcomeConfig ?? new WelcomeConfig
                    {
                        Enabled = true,
                        Title = "Welcome to the server",
                        Body = "Welcome! This is a test of the welcome screen.",
                        ButtonLabel = "OK"
                    }, cmd.Id);
                    return CmdResult.Waiting;

                default:
                    // the backend only sends the types above. anything else is
                    // not run (the web console goes over RCON, not through here)
                    PrintWarning($"Unknown command type {cmd.Command} ({cmd.Id}), not run");
                    return CmdResult.Failed;
            }
        }

        private CmdResult Invalid(PendingCommand cmd)
        {
            PrintWarning($"{cmd.Command}: invalid steam id {cmd.Target}");
            return CmdResult.Failed;
        }

        // Remove can fire OnUserUnbanned, which the dashboard already knows about
        private void RemoveServerUser(ulong steamId)
        {
            _suppressUnbanReport.Add(steamId);
            try
            {
                ServerUsers.Remove(steamId);
                ServerUsers.Save();
            }
            finally
            {
                _suppressUnbanReport.Remove(steamId);
            }
        }

        // ended time bans stay in users.cfg until someone removes them. the
        // backend knows about the end already, so no console unban report
        private void SweepExpiredBans()
        {
            List<ulong> ended = null;
            foreach (var u in ServerUsers.GetAll(ServerUsers.UserGroup.Banned))
            {
                if (u == null || !u.IsExpired) continue;
                if (ended == null) ended = new List<ulong>();
                ended.Add(u.steamid);
            }
            if (ended == null) return;
            foreach (var id in ended)
            {
                RemoveServerUser(id);
                Puts($"Time ban ended for {id}, removed from the ban list");
            }
        }

        // users.cfg has one entry per player, granting a role would quietly lift a ban
        private void GrantRole(ulong steamId, bool owner, string fallbackName)
        {
            var existing = ServerUsers.Get(steamId);
            if (existing != null && existing.group == ServerUsers.UserGroup.Banned)
            {
                Puts($"{(owner ? "grant_owner" : "grant_moderator")}: {steamId} is banned, skipped (unban first)");
                return;
            }

            string name = ResolveName(steamId);
            if (string.IsNullOrEmpty(name)) name = string.IsNullOrEmpty(fallbackName) ? "unnamed" : fallbackName;
            ServerUsers.Set(steamId, owner ? ServerUsers.UserGroup.Owner : ServerUsers.UserGroup.Moderator,
                name, "Granted via SurvivalAdmins dashboard");
            ServerUsers.Save();

            // online: right away, otherwise on the next join
            var p = BasePlayer.FindByID(steamId);
            if (p != null && p.IsConnected && p.net != null && p.net.connection != null)
            {
                p.net.connection.authLevel = owner ? 2u : 1u;
                p.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
                p.SendNetworkUpdateImmediate();
                p.ChatMessage(owner
                    ? "<color=#f97316>[SurvivalAdmins]</color> You are now an <color=#f97316>admin</color> on this server."
                    : "<color=#f97316>[SurvivalAdmins]</color> You are now a <color=#38bdf8>moderator</color> on this server.");
            }
            Puts($"Granted {(owner ? "owner" : "moderator")} rights to {name} ({steamId})");
        }

        private void RemoveRole(ulong steamId)
        {
            var entry = ServerUsers.Get(steamId);
            if (entry == null || (entry.group != ServerUsers.UserGroup.Owner && entry.group != ServerUsers.UserGroup.Moderator))
            {
                Puts($"remove_admin: {steamId} is not an owner or moderator, skipped");
                return;
            }

            string oldRole = entry.group == ServerUsers.UserGroup.Owner ? "owner" : "moderator";
            RemoveServerUser(steamId);

            // online: take the rights away now, not on his next reconnect
            var p = BasePlayer.FindByID(steamId);
            if (p != null && p.IsConnected && p.net != null && p.net.connection != null)
            {
                p.net.connection.authLevel = 0;
                p.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, false);
                p.SendNetworkUpdateImmediate();
            }
            Puts($"Removed {oldRole} rights from {steamId}");
        }

        #endregion

        #region Chat mutes

        // steam id, mute. no expiry = permanent. the data file is the truth
        // between reloads, the backend sync is only best effort
        private readonly Dictionary<ulong, MuteEntry> _activeMutes = new Dictionary<ulong, MuteEntry>();
        private const string MuteDataFile = "SurvivalAdminsMutes";

        // expired entries no longer count, the sweep removes them later
        private bool IsChatMuted(ulong steamId)
        {
            MuteEntry m;
            return _activeMutes.TryGetValue(steamId, out m) && !(m.ExpiresAtUtc.HasValue && m.ExpiresAtUtc.Value <= DateTime.UtcNow);
        }

        private static string FormatMuteRemaining(MuteEntry m)
        {
            if (m == null || !m.ExpiresAtUtc.HasValue) return "permanently";
            var diff = m.ExpiresAtUtc.Value - DateTime.UtcNow;
            if (diff.TotalSeconds <= 0) return "expired";
            if (diff.TotalMinutes < 60) return $"for {Math.Max(1, (int)diff.TotalMinutes)} more min";
            if (diff.TotalHours < 24) return $"for {(int)diff.TotalHours}h {diff.Minutes}m more";
            return $"for {(int)diff.TotalDays}d {diff.Hours}h more";
        }

        private void SendMuteNotice(BasePlayer player, string context)
        {
            if (player == null || !player.IsConnected) return;
            MuteEntry m;
            if (!_activeMutes.TryGetValue(player.userID, out m) || m == null) return;

            string reason = string.IsNullOrEmpty(m.Reason) ? "no reason given" : m.Reason;
            string remaining = FormatMuteRemaining(m);

            if (context == "connect")
            {
                player.ChatMessage("<color=#a78bfa>[SurvivalAdmins]</color> You are currently <color=#f87171>muted in global chat</color>.");
                player.ChatMessage($"<color=#a78bfa>Reason:</color> {reason}");
                player.ChatMessage($"<color=#a78bfa>Duration:</color> muted {remaining}. You will not see messages from other players until you are unmuted.");
            }
            else if (context == "send_blocked")
            {
                player.ChatMessage($"<color=#a78bfa>[SurvivalAdmins]</color> You are muted ({remaining}). Reason: <color=#fbbf24>{reason}</color>");
            }
            else
            {
                player.ChatMessage($"<color=#a78bfa>[SurvivalAdmins]</color> You have been muted: <color=#fbbf24>{reason}</color> ({remaining}).");
            }
        }

        private static void SendUnmuteNotice(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            player.ChatMessage("<color=#4ade80>[SurvivalAdmins]</color> Your chat mute has been <color=#4ade80>lifted</color>. You can chat again.");
        }

        private void LoadMutes()
        {
            try
            {
                var stored = Interface.Oxide.DataFileSystem.ReadObject<MutesFile>(MuteDataFile);
                _activeMutes.Clear();
                if (stored?.Mutes == null) return;
                int expired = 0;
                foreach (var kv in stored.Mutes)
                {
                    ulong sid;
                    if (!ulong.TryParse(kv.Key, out sid) || kv.Value == null) continue;
                    if (kv.Value.ExpiresAtUtc.HasValue && kv.Value.ExpiresAtUtc.Value <= DateTime.UtcNow)
                    {
                        expired++;
                        continue;
                    }
                    _activeMutes[sid] = kv.Value;
                }
                Puts($"Loaded {_activeMutes.Count} active chat mute(s), {expired} expired and dropped");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the mutes: {ex.Message}");
            }
        }

        private void SaveMutes()
        {
            try
            {
                var file = new MutesFile();
                foreach (var kv in _activeMutes) file.Mutes[kv.Key.ToString()] = kv.Value;
                Interface.Oxide.DataFileSystem.WriteObject(MuteDataFile, file);
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not save the mutes: {ex.Message}");
            }
        }

        private void CleanupExpiredMutes()
        {
            if (_activeMutes.Count == 0) return;
            var now = DateTime.UtcNow;
            var expired = _activeMutes.Where(kv => kv.Value?.ExpiresAtUtc != null && kv.Value.ExpiresAtUtc.Value <= now)
                .Select(kv => kv.Key).ToList();
            if (expired.Count == 0) return;
            foreach (var sid in expired)
            {
                _activeMutes.Remove(sid);
                SendUnmuteNotice(BasePlayer.FindByID(sid));
                Puts($"Chat mute expired for {sid}");
            }
            SaveMutes();
        }

        #endregion
    }
}
