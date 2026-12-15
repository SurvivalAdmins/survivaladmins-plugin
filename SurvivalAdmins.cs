// SurvivalAdmins - server side of https://survivaladmins.aurexion.de
// (c) 2026 Daniel Hein / Aurexion. Proprietary, all rights reserved.
// Only for use with the SurvivalAdmins service. No redistribution, no resale,
// no repointing at another backend without written permission.
// Keep this header and the [Info] attribution intact. No warranty. support@aurexion.de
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
    [Info("SurvivalAdmins", "De4thpr0x4 (Aurexion)", "26.12.15")]
    [Description("Forwards Rust gameplay events to the SurvivalAdmins dashboard. Proprietary, see header.")]
    public class SurvivalAdmins : RustPlugin
    {
        #region Config
        PluginConfig config;
        bool configured;

        // server_code + shared_secret come from the dashboard
        class PluginConfig
        {
            [JsonProperty("api_base_url")]
            public string ApiBaseUrl { get; set; } = "https://api.survivaladmins.aurexion.de";

            [JsonProperty("map_render_enabled")]
            public bool MapRenderEnabled { get; set; } = true;

            // png size in px, 256..8192
            [JsonProperty("map_render_resolution")]
            public int MapRenderResolution { get; set; } = 3072;

            // ms per frame for the render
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

        class CategoryFlags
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
            config = new PluginConfig();
            SaveConfig();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                config = Config.ReadObject<PluginConfig>();
                if (config == null) LoadDefaultConfig();
            }
            catch
            {
                PrintWarning("Config is invalid, writing defaults.");
                LoadDefaultConfig();
            }
            SaveConfig();
        }

        protected override void SaveConfig() => Config.WriteObject(config, true);

        string Url(string path) => (config.ApiBaseUrl ?? "").TrimEnd('/') + path;
        #endregion

        #region Data shapes
        // one /ingest event
        class QueuedEvent
        {
            [JsonProperty("time")] public string At;
            [JsonProperty("event_type")] public string Type;
            [JsonProperty("category")] public string Category;
            [JsonProperty("steam_id")] public string SteamId;
            [JsonProperty("target_id")] public string TargetId;
            [JsonProperty("data")] public Dictionary<string, object> Data;
        }

        class JsonPos
        {
            [JsonProperty("x")] public double X;
            [JsonProperty("y")] public double Y;
            [JsonProperty("z")] public double Z;
        }

        class PlayerPosition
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

        // two ids as dict key
        struct PairKey : IEquatable<PairKey>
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

        class PendingCommandsResponse
        {
            [JsonProperty("commands")] public List<PendingCommand> Commands;
            [JsonProperty("welcome")] public WelcomeConfig Welcome;
            [JsonProperty("starter_kit")] public StarterKitConfig StarterKit;
            [JsonProperty("discord_gate")] public DiscordGateConfig DiscordGate;
            [JsonProperty("latest_plugin_version")] public string LatestPluginVersion;
            [JsonProperty("anticheat")] public bool Anticheat;
            [JsonProperty("origin_items")] public List<string> OriginItems;
        }

        class PendingCommand
        {
            [JsonProperty("id")] public string Id;
            [JsonProperty("command")] public string Command;
            [JsonProperty("target_steam_id")] public string Target;
            [JsonProperty("target_username")] public string TargetName;
            [JsonProperty("reason")] public string Reason;
            [JsonProperty("duration_seconds")] public long Duration;
        }

        class WelcomeConfig
        {
            [JsonProperty("enabled")] public bool Enabled;
            [JsonProperty("title")] public string Title;
            [JsonProperty("body")] public string Body;
            [JsonProperty("button_label")] public string ButtonLabel;
        }

        class DiscordGateConfig
        {
            [JsonProperty("enabled")] public bool Enabled;
            [JsonProperty("invite_url")] public string InviteUrl;
        }

        class StarterKitItem
        {
            [JsonProperty("shortname")] public string Shortname;
            [JsonProperty("amount")] public int Amount;
            [JsonProperty("skin")] public ulong Skin;
        }

        class StarterKitConfig
        {
            [JsonProperty("enabled")] public bool Enabled;
            [JsonProperty("items")] public List<StarterKitItem> Items = new List<StarterKitItem>();
        }

        // data files
        class WelcomeFile
        {
            [JsonProperty("seen")] public List<string> Seen = new List<string>();
        }

        class LinkedFile
        {
            [JsonProperty("linked")] public List<string> Linked = new List<string>();
        }

        class MuteEntry
        {
            [JsonProperty("expires_at_utc")] public DateTime? ExpiresAtUtc;
            [JsonProperty("reason")] public string Reason;
        }

        class MutesFile
        {
            [JsonProperty("mutes")] public Dictionary<string, MuteEntry> Mutes = new Dictionary<string, MuteEntry>();
        }

        class WipeFingerprint
        {
            [JsonProperty("seed")] public uint Seed;
            [JsonProperty("size")] public uint Size;
            [JsonProperty("save_created_utc")] public DateTime SaveCreatedUtc;
        }

        class KitGrantedFile
        {
            [JsonProperty("wipe_id")] public string WipeId = "";
            [JsonProperty("granted")] public List<string> Granted = new List<string>();
        }

        class MapUploadMark
        {
            [JsonProperty("map")] public string Map;
        }
        #endregion

        #region Lifecycle
        // category hooks - off in Init, back on in OnServerInitialized
        static readonly string[] LootHooks =
        {
            nameof(OnLootEntity), nameof(OnPlayerLootEnd), nameof(OnItemRemovedFromContainer),
            nameof(OnItemDropped), nameof(OnItemPickup)
        };
        static readonly string[] EntityHooks =
        {
            nameof(OnEntityBuilt), nameof(OnStructureUpgraded), nameof(OnStructureDemolish),
            nameof(OnCupboardDeauthorize), nameof(OnCupboardClearList),
            nameof(OnCodeEntered), nameof(OnCodeChanged), nameof(OnDoorOpened)
        };
        // entity or loot
        static readonly string[] TrustHooks =
        {
            nameof(OnCupboardAuthorize), nameof(OnCupboardAssign),
            nameof(OnTeamAcceptInvite), nameof(OnTeamLeave), nameof(OnTeamKick)
        };
        static readonly string[] RaidHooks =
        {
            nameof(OnExplosiveThrown), nameof(OnExplosiveDropped), nameof(OnRocketLaunched)
        };
        static readonly string[] FarmingHooks =
        {
            nameof(OnDispenserGather), nameof(OnDispenserBonus), nameof(OnCollectiblePickup), nameof(OnGrowableGathered)
        };
        static readonly string[] AdminHooks = { nameof(OnServerCommand) };
        static readonly string[] AnticheatHooks =
        {
            nameof(OnPlayerViolation), nameof(OnWeaponFired), nameof(OnPlayerAttack)
        };
        // only while origin list is set
        static readonly string[] OriginHooks =
        {
            nameof(OnItemSplit), nameof(OnItemStacked), nameof(OnItemCraftFinished)
        };

        bool addHookOn;
        bool killHookOn;
        bool unloading;

        static bool IsSet(string value) => !string.IsNullOrEmpty(value) && value != "REPLACE-ME";

        void Init()
        {
            configured = IsSet(config?.ServerCode) && IsSet(config?.SharedSecret);
            processDiffs = ProcessPendingDiffs;
            foreach (var hooks in new[] { LootHooks, EntityHooks, TrustHooks, RaidHooks, FarmingHooks, AdminHooks, AnticheatHooks, OriginHooks })
                SetHooks(hooks, false);
            Unsubscribe(nameof(OnItemAddedToContainer));
            Unsubscribe(nameof(OnEntityKill));
        }

        void SetHooks(string[] hooks, bool on)
        {
            foreach (var hook in hooks)
            {
                if (on) Subscribe(hook);
                else Unsubscribe(hook);
            }
        }

        // only while a loot panel is open
        void SetItemAddHook(bool on)
        {
            if (on == addHookOn) return;
            addHookOn = on;
            if (on) Subscribe(nameof(OnItemAddedToContainer));
            else Unsubscribe(nameof(OnItemAddedToContainer));
        }

        // only while damage buckets exist
        void SetKillHook(bool on)
        {
            if (on == killHookOn) return;
            killHookOn = on;
            if (on) Subscribe(nameof(OnEntityKill));
            else Unsubscribe(nameof(OnEntityKill));
        }

        void OnServerInitialized()
        {
            if (!configured)
            {
                PrintWarning("server_code and shared_secret are not set. Put the values from the web dashboard into " +
                             "oxide/config/SurvivalAdmins.json, then run: oxide.reload SurvivalAdmins");
                return;
            }

            var cats = config.Categories;
            SetHooks(LootHooks, cats.Loot);
            SetHooks(EntityHooks, cats.Entity);
            SetHooks(TrustHooks, cats.Entity || cats.Loot);
            SetHooks(RaidHooks, cats.Raid);
            SetHooks(FarmingHooks, cats.Farming);
            SetHooks(AdminHooks, cats.Admin);

            foreach (var p in BasePlayer.activePlayerList)
                if (p != null) RememberName(p.userID, p.displayName);
            foreach (var p in BasePlayer.sleepingPlayerList)
                if (p != null) RememberName(p.userID, p.displayName);

            Every(config.FlushIntervalSeconds, () => FlushBuffer(false), nameof(FlushBuffer));
            Every(1f, Housekeeping);

            try
            {
                ServicePointManager.DefaultConnectionLimit = 10;
                ServicePointManager.MaxServicePointIdleTime = 60000;
                var sp = ServicePointManager.FindServicePoint(new Uri(config.ApiBaseUrl));
                sp.ConnectionLimit = 10;
                sp.MaxIdleTime = 60000;
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not tune ServicePointManager, carrying on: {ex.Message}");
            }

            if (cats.Players && config.PositionIntervalSeconds > 0)
                Every(config.PositionIntervalSeconds, BroadcastPlayerPositions);
            if (config.CommandPollIntervalSeconds > 0)
                Every(config.CommandPollIntervalSeconds, PollPendingCommands);
            if (cats.Farming)
                Every(30f, FlushFarmingBuffer);

            Every(0.2f, EnforceFreezePositions);

            LoadMutes();
            Every(30f, CleanupExpiredMutes);
            LoadWelcomeSeen();
            LoadDiscordLinked();

            foreach (var p in BasePlayer.activePlayerList)
            {
                if (p != null && !Sessions.ContainsKey(p.UserIDString))
                    Sessions[p.UserIDString] = DateTime.UtcNow;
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

        void Unload()
        {
            unloading = true;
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

        // timer that survives an exception
        Timer Every(float seconds, Action action, string name = null)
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
        bool updateAvailable;
        string latestVersion;

        // name cache, misses kept 2 min
        readonly Dictionary<ulong, string> Names = new Dictionary<ulong, string>();
        readonly Dictionary<ulong, float> NameMisses = new Dictionary<ulong, float>();

        static bool IsStaff(BasePlayer player) => player.IsAdmin || ServerUsers.Is(player.userID, ServerUsers.UserGroup.Moderator);

        static bool IsRealSteamId(ulong id) => id >= 76561197960265728UL && id < 76561202255233023UL;

        static string Iso(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        static JsonPos Pos(Vector3 p) => new JsonPos { X = Math.Round(p.x, 2), Y = Math.Round(p.y, 2), Z = Math.Round(p.z, 2) };

        // item shortname, prefab as fallback
        static string WeaponItem(HitInfo info) => info?.Weapon?.GetItem()?.info?.shortname ?? info?.WeaponPrefab?.ShortPrefabName;

        // prefab first (raids)
        static string WeaponPrefab(HitInfo info) => info?.WeaponPrefab?.ShortPrefabName ?? info?.Weapon?.GetItem()?.info?.shortname;

        // version format 26.09.24
        void CheckForPluginUpdate(string latest)
        {
            if (string.IsNullOrEmpty(latest) || latest == latestVersion) return;
            latestVersion = latest;

            var parts = latest.Split('.');
            int major, minor, patch;
            if (parts.Length < 3 || !int.TryParse(parts[0], out major) || !int.TryParse(parts[1], out minor)
                || !int.TryParse(parts[2], out patch))
                return;

            int cmp = major.CompareTo(Version.Major);
            if (cmp == 0) cmp = minor.CompareTo(Version.Minor);
            if (cmp == 0) cmp = patch.CompareTo(Version.Patch);
            updateAvailable = cmp > 0;
            if (!updateAvailable) return;

            PrintWarning($"Update available: v{latest} (installed v{Version}). Download it from the SurvivalAdmins dashboard.");
            foreach (var p in BasePlayer.activePlayerList)
                if (p != null && p.IsConnected && IsStaff(p)) SendUpdateNotice(p);
        }

        static void SendUpdateNotice(BasePlayer player) =>
            player.ChatMessage("<color=#f97316>[SurvivalAdmins]</color> Your Plugin has an Update! Please install the latest Version for better experience.");

        string ResolveName(ulong steamId)
        {
            if (steamId == 0) return null;
            string name;
            if (Names.TryGetValue(steamId, out name)) return name;

            float now = UnityEngine.Time.realtimeSinceStartup;
            float missedAt;
            if (NameMisses.TryGetValue(steamId, out missedAt) && now - missedAt < 120f) return null;

            var p = BasePlayer.FindByID(steamId) ?? BasePlayer.FindSleeping(steamId);
            if (p != null && !string.IsNullOrEmpty(p.displayName))
            {
                RememberName(steamId, p.displayName);
                return p.displayName;
            }
            if (NameMisses.Count > 5000) NameMisses.Clear();
            NameMisses[steamId] = now;
            return null;
        }

        void RememberName(ulong steamId, string name)
        {
            if (steamId == 0 || string.IsNullOrEmpty(name)) return;
            if (Names.Count > 20000) Names.Clear();
            Names[steamId] = name;
            NameMisses.Remove(steamId);
        }
        #endregion

        #region Positions
        bool posBusy;

        void BroadcastPlayerPositions()
        {
            if (posBusy) return;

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
            posBusy = true;
            Post("/player-positions", body, 8f, (code, _) =>
            {
                posBusy = false;
                if (code != 0 && (code < 200 || code >= 300))
                    PrintWarning($"Position broadcast failed: HTTP {code}");
            });
        }
        #endregion

        #region Connection + bans
        // steam id, connected at
        readonly Dictionary<string, DateTime> Sessions = new Dictionary<string, DateTime>();

        // dashboard bans/unbans - don't report back
        readonly HashSet<ulong> SkipBanReport = new HashSet<ulong>();
        readonly HashSet<ulong> SkipUnbanReport = new HashSet<ulong>();

        void OnPlayerConnected(BasePlayer player)
        {
            if (player == null) return;
            Sessions[player.UserIDString] = DateTime.UtcNow;
            RememberName(player.userID, player.displayName);

            if (updateAvailable && IsStaff(player))
                timer.Once(8f, () =>
                {
                    if (player != null && player.IsConnected) SendUpdateNotice(player);
                });

            if (IsChatMuted(player.userID))
                timer.Once(2.0f, () =>
                {
                    if (player != null && player.IsConnected) SendMuteNotice(player, "connect");
                });

            // discord gate replaces welcome
            if (GateOn)
                TryShowDiscordGate(player);
            else if (welcomeCfg != null && welcomeCfg.Enabled && !WelcomeSeen.Contains(player.userID))
            {
                var pid = player.userID;
                timer.Once(5.0f, () =>
                {
                    var p = BasePlayer.FindByID(pid);
                    if (p != null && p.IsConnected && welcomeCfg != null && welcomeCfg.Enabled
                        && !WelcomeSeen.Contains(pid) && !WelcomeOpen.Contains(pid))
                        ShowWelcomeScreen(p, welcomeCfg, null);
                });
            }

            // starter kit -> OnPlayerRespawned

            if (!config.Categories.Connection) return;
            EnqueueEvent("player_connected", "connection", player.UserIDString, player.displayName, null,
                new Dictionary<string, object> { { "ip", player.net?.connection?.ipaddress ?? "" } });
        }

        void OnPlayerRespawned(BasePlayer player) => ScheduleStarterKit(player);

        // reconnect, body wakes up
        void OnPlayerSleepEnded(BasePlayer player) => ScheduleStarterKit(player);

        void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            if (player == null) return;
            EndLoot(player.userID);
            CleanupPlayerWarning(player.userID);
            CleanupWelcome(player.userID);
            CleanupDiscordGate(player.userID);
            KitPending.Remove(player.userID);

            double sessionMinutes = 0;
            DateTime connectedAt;
            if (Sessions.TryGetValue(player.UserIDString, out connectedAt))
            {
                sessionMinutes = Math.Round((DateTime.UtcNow - connectedAt).TotalMinutes, 1);
                Sessions.Remove(player.UserIDString);
            }

            if (!config.Categories.Connection) return;
            EnqueueEvent("player_disconnected", "connection", player.UserIDString, player.displayName, null,
                new Dictionary<string, object>
                {
                    { "reason", reason ?? "" },
                    { "session_minutes", sessionMinutes }
                });
        }

        void OnUserKicked(IPlayer player, string reason)
        {
            if (!config.Categories.Connection || player == null) return;
            EnqueueEvent("player_kicked", "connection", player.Id, player.Name, null,
                new Dictionary<string, object> { { "reason", reason ?? "" } });
        }

        void OnUserBanned(string name, string id, string address, string reason)
        {
            ulong steamId;
            bool parsed = ulong.TryParse(id, out steamId);

            if (config.Categories.Connection)
                EnqueueEvent("player_banned", "connection", id, name, null,
                    new Dictionary<string, object> { { "address", address ?? "" }, { "reason", reason ?? "" } });

            if (parsed && SkipBanReport.Contains(steamId)) return;

            // console ban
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

        // console unban, otherwise backend bans again on connect
        void OnUserUnbanned(string name, string id, string ipAddress)
        {
            ulong steamId;
            bool parsed = ulong.TryParse(id, out steamId);

            if (config.Categories.Connection)
                EnqueueEvent("player_unbanned", "connection", id, name, null,
                    new Dictionary<string, object> { { "address", ipAddress ?? "" } });

            if (parsed && SkipUnbanReport.Contains(steamId)) return;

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

        void ReportBans(List<object> bans, string label, string logId)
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

        // push users.cfg bans once on load
        void SyncExistingBans()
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
        void LogChat(BasePlayer player, string message, ConVar.Chat.ChatChannel channel, bool blocked = false)
        {
            if (!config.Categories.Chat) return;
            var data = new Dictionary<string, object>
            {
                { "channel", channel.ToString() },
                { "message", message }
            };
            if (blocked) data["blocked_reason"] = "muted";
            EnqueueEvent(blocked ? "chat_message_blocked" : "chat_message", "chat",
                player.UserIDString, player.displayName, null, data);
        }

        object OnPlayerChat(BasePlayer player, string message, ConVar.Chat.ChatChannel channel)
        {
            if (player == null || string.IsNullOrEmpty(message)) return null;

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

            // only global gets resent by hand
            if (MuteList.Count == 0 || channel != ConVar.Chat.ChatChannel.Global)
            {
                LogChat(player, message, channel);
                return null;
            }

            // muted listeners: send it ourselves
            try
            {
                var senderId = player.userID;
                var senderName = player.displayName ?? "";
                var color = player.IsAdmin ? "#aaff55" : "#5af";
                foreach (var listener in BasePlayer.activePlayerList)
                {
                    if (listener == null || !listener.IsConnected) continue;
                    if (listener.userID != senderId && IsChatMuted(listener.userID)) continue;
                    // chat.add2 = channel, id, text, name, colour
                    listener.SendConsoleCommand("chat.add2", (int)channel, player.UserIDString, message, senderName, color);
                }
                Puts($"[CHAT] {senderName} ({senderId}): {message}");
            }
            catch (Exception ex)
            {
                PrintWarning($"Resending chat by hand failed: {ex.Message}");
                LogChat(player, message, channel);
                return null;
            }

            LogChat(player, message, channel);
            return true;
        }
        #endregion

        #region Combat
        void OnEntityDeath(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null) return;

            var victim = entity as BasePlayer;
            if (victim != null)
            {
                EndLoot(victim.userID);
                if (!config.Categories.Combat) return;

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

            if (config.Categories.Loot)
            {
                try { OnStorageDeath(entity, info); }
                catch (Exception ex) { PrintWarning($"Logging a destroyed box failed: {ex.Message}"); }
            }

            if (!config.Categories.Raid || !IsStructuralTarget(entity)) return;

            var raider = info?.InitiatorPlayer;
            if (raider == null)
            {
                // collapse
                TryAttributeCollapse(entity);
                return;
            }
            if (!IsSelfOrTeammate(raider, entity)) MarkBuildingRaided(entity, raider);
            RecordRaidDamage(raider, entity, info, destroyed: true);
            RecordEntityDamage(raider, entity, info, destroyed: true);
            DropEntityBucket(EntityKey(raider, entity));
        }

        // hot path, keep it cheap
        object OnEntityTakeDamage(BaseCombatEntity entity, HitInfo info)
        {
            if (entity == null) return null;

            // god mode while welcome / gate is up
            if (WelcomeOpen.Count > 0 || GateOpen.Count > 0)
            {
                var held = entity as BasePlayer;
                if (held != null && (WelcomeOpen.Contains(held.userID) || GateOpen.Contains(held.userID)))
                    return true;
            }

            if (info == null || !config.Categories.Raid || !IsStructuralTarget(entity)) return null;
            var attacker = info.InitiatorPlayer;
            if (attacker == null) return null; // decay, npcs

            // explosives + fire only for raid_damage
            if (IsExplosiveDamage(info))
            {
                if (!IsSelfOrTeammate(attacker, entity)) MarkBuildingRaided(entity, attacker);
                RecordRaidDamage(attacker, entity, info, destroyed: false);
            }
            RecordEntityDamage(attacker, entity, info, destroyed: false);
            return null;
        }

        // only subscribed while there are damage buckets
        void OnEntityKill(BaseNetworkable networkable)
        {
            if (EntityDamage.Count == 0) return;
            var entity = networkable as BaseCombatEntity;
            if (entity == null || entity.net == null || !IsStructuralTarget(entity)) return;

            EntityDamageState recent;
            if (!LastHit.TryGetValue(entity.net.ID.Value, out recent)) return;
            if (MarkDestroyed(recent.EntityNetId))
            {
                EmitEntity(recent, true);
                DropEntityBucket(recent.Key);
            }
        }

        void OnServerSave()
        {
            if (Raids.Count == 0 && EntityDamage.Count == 0) return;
            FlushAllRaids();
            FlushAllEntityDamage();
        }

        void OnServerShutdown()
        {
            FlushAllRaids();
            FlushAllEntityDamage();
            FlushBuffer(true);
        }
        #endregion

        #region Loot + building
        // loot tracking: containers of looted entity are diffed on the next tick
        // own boxes -> box_*, world loot -> loot_opened / item_taken

        class Looter
        {
            public string Name;
            public Dictionary<string, int> Inventory; // machines only
        }

        class TrackedBox
        {
            public BaseEntity Entity;
            public ulong Id; // net id of the looted entity
            public ulong LogId; // origin box for a loot bag
            public string Prefab;
            public string Kind; // storage / corpse / backpack / drop
            public ulong OwnerId;
            public string OwnerName;
            public Vector3 Position;
            public bool PlayerOwned;
            public bool Machine; // oven, recycler, mixing table ...
            public ulong CorpseOf; // corpse / backpack: whose it was
            public readonly List<ItemContainer> Containers = new List<ItemContainer>();
            public Dictionary<string, int> Baseline = new Dictionary<string, int>();
            public readonly Dictionary<ulong, Looter> Looters = new Dictionary<ulong, Looter>();
            public readonly Dictionary<string, List<ulong>> UidsIn = new Dictionary<string, List<ulong>>();
            public readonly Dictionary<string, List<ulong>> UidsOut = new Dictionary<string, List<ulong>>();
            public readonly Dictionary<string, Dictionary<ulong, int>> StackIn = new Dictionary<string, Dictionary<ulong, int>>();
            public readonly Dictionary<string, Dictionary<ulong, int>> StackOut = new Dictionary<string, Dictionary<ulong, int>>();
            // actor 0 = unknown
            public readonly Dictionary<ulong, HashSet<string>> Dirty = new Dictionary<ulong, HashSet<string>>();
        }

        // last item taken out of an inventory
        class RecentRemoval
        {
            public ulong Player;
            public string Name;
            public DateTime At;
        }

        class DropOrigin
        {
            public ulong BoxId;
            public string Prefab;
            public ulong OwnerId;
            public string OwnerName;
            public DateTime At;
        }

        readonly Dictionary<ulong, TrackedBox> Boxes = new Dictionary<ulong, TrackedBox>(); // entity net id
        readonly Dictionary<ulong, TrackedBox> BoxByContainer = new Dictionary<ulong, TrackedBox>(); // ItemContainer uid
        readonly Dictionary<ulong, ulong> Looting = new Dictionary<ulong, ulong>(); // player, entity net id
        readonly List<TrackedBox> DirtyBoxes = new List<TrackedBox>();
        readonly List<TrackedBox> DiffWork = new List<TrackedBox>();
        bool diffScheduled;
        Action processDiffs;
        readonly Dictionary<ulong, DropOrigin> DropOrigins = new Dictionary<ulong, DropOrigin>(); // loot bag net id
        readonly Dictionary<ulong, RecentRemoval> RecentRemovals = new Dictionary<ulong, RecentRemoval>(); // item uid

        static readonly Dictionary<int, string> BlueprintKeys = new Dictionary<int, string>();

        static string ItemKey(Item item)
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

        static Dictionary<string, int> CountItems(List<ItemContainer> containers)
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

        static Dictionary<string, int> CountPlayerItems(BasePlayer player)
        {
            if (player == null || player.inventory == null) return new Dictionary<string, int>();
            return CountItems(new List<ItemContainer>
            {
                player.inventory.containerMain,
                player.inventory.containerBelt,
                player.inventory.containerWear
            });
        }

        static void CollectContainers(BaseEntity entity, List<ItemContainer> list)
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

        // machines change their own contents
        static readonly string[] MachinePrefabParts =
        {
            "mixingtable", "researchtable", "composter", "repairbench", "workbench",
            "planter", "trough", "generator", "fuel"
        };

        static bool IsMachine(BaseEntity entity)
        {
            if (entity is BaseOven || entity is Recycler) return true;
            var prefab = entity.ShortPrefabName ?? "";
            foreach (var part in MachinePrefabParts)
                if (prefab.Contains(part)) return true;
            return false;
        }

        TrackedBox CreateBox(BaseEntity entity, ulong netId)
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
                if (DropOrigins.TryGetValue(netId, out origin))
                {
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

        void RegisterBox(TrackedBox box)
        {
            Boxes[box.Id] = box;
            foreach (var c in box.Containers)
                if (c != null) BoxByContainer[c.uid.Value] = box;
            SetItemAddHook(true);
        }

        void ReleaseBox(TrackedBox box)
        {
            Boxes.Remove(box.Id);
            foreach (var c in box.Containers)
                if (c != null) BoxByContainer.Remove(c.uid.Value);
            foreach (var pid in box.Looters.Keys)
                Looting.Remove(pid);
            box.Looters.Clear();
            if (box.Dirty.Count > 0)
            {
                box.Dirty.Clear();
                DirtyBoxes.Remove(box);
            }
        }

        // owner / team / authed / foreign / world
        static string Relation(BasePlayer player, ulong ownerId, BaseEntity entity)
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

        Dictionary<string, object> BoxData(TrackedBox box)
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

        void OnLootEntity(BasePlayer player, BaseEntity entity)
        {
            if (!config.Categories.Loot || player == null || entity == null) return;

            ulong pid = player.userID;
            EndLoot(pid);
            if (entity.net == null) return;
            ulong netId = entity.net.ID.Value;

            TrackedBox box;
            if (Boxes.TryGetValue(netId, out box))
                FlushBoxDiffs(box);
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
            Looting[pid] = netId;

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

            NextTick(() => AdoptLootContainers(player, box));
        }

        void AdoptLootContainers(BasePlayer player, TrackedBox box)
        {
            if (player == null || player.inventory == null || player.inventory.loot == null) return;
            if (!Boxes.ContainsKey(box.Id) || !box.Looters.ContainsKey(player.userID)) return;
            var looted = player.inventory.loot.containers;
            if (looted == null) return;
            foreach (var c in looted)
            {
                if (c == null || box.Containers.Contains(c) || BoxByContainer.ContainsKey(c.uid.Value)) continue;
                box.Containers.Add(c);
                BoxByContainer[c.uid.Value] = box;
                foreach (var kv in CountItems(new List<ItemContainer> { c }))
                {
                    int have;
                    box.Baseline.TryGetValue(kv.Key, out have);
                    box.Baseline[kv.Key] = have + kv.Value;
                }
            }
        }

        void OnPlayerLootEnd(PlayerLoot loot)
        {
            if (loot == null) return;
            var player = loot.GetComponent<BasePlayer>();
            if (player != null) EndLoot(player.userID);
        }

        void EndLoot(ulong pid)
        {
            ulong netId;
            if (!Looting.TryGetValue(pid, out netId)) return;
            Looting.Remove(pid);
            TrackedBox box;
            if (!Boxes.TryGetValue(netId, out box)) return;
            try
            {
                FlushBoxDiffs(box);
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

        void OnItemAddedToContainer(ItemContainer container, Item item) => TrackItemMove(container, item, true);

        void OnItemRemovedFromContainer(ItemContainer container, Item item) => TrackItemMove(container, item, false);

        static bool IsSingle(Item item) => item != null && item.info != null && item.info.stackable <= 1;

        static List<string> UidStrings(List<ulong> uids)
        {
            var list = new List<string>(uids.Count);
            foreach (var u in uids) list.Add(u.ToString());
            return list;
        }

        static List<ulong> TakeUids(Dictionary<string, List<ulong>> map, string key)
        {
            List<ulong> list;
            if (!map.TryGetValue(key, out list)) return null;
            map.Remove(key);
            return list.Count > 0 ? list : null;
        }

        // hot path
        void TrackItemMove(ItemContainer container, Item item, bool added)
        {
            if (container == null || item == null) return;
            if (added && pendingSplit != null) MatchSplit(item, container);
            var owner = container.playerOwner;
            // real players only
            if (!added && owner != null && IsTracked(item) && IsRealSteamId(owner.userID))
                RememberPlayerRemoval(owner, item);
            if (Boxes.Count == 0) return;

            TrackedBox box;
            if (BoxByContainer.TryGetValue(container.uid.Value, out box))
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
                    NoteStack(added ? box.StackIn : box.StackOut, key, item.uid.Value, item.amount);
                ulong only = 0;
                if (box.Looters.Count == 1)
                    foreach (var k in box.Looters.Keys) only = k;
                MarkDirty(box, only, key);
                return;
            }

            if (owner == null) return;
            ulong netId;
            if (Looting.TryGetValue(owner.userID, out netId) && Boxes.TryGetValue(netId, out box))
                MarkDirty(box, owner.userID, ItemKey(item));
        }

        void MarkDirty(TrackedBox box, ulong actor, string key)
        {
            if (key == null) return;
            if (box.Machine && actor == 0) return;
            HashSet<string> keys;
            if (!box.Dirty.TryGetValue(actor, out keys))
            {
                keys = new HashSet<string>();
                box.Dirty[actor] = keys;
                if (box.Dirty.Count == 1) DirtyBoxes.Add(box);
            }
            keys.Add(key);
            if (!diffScheduled)
            {
                diffScheduled = true;
                NextTick(processDiffs);
            }
        }

        void ProcessPendingDiffs()
        {
            diffScheduled = false;
            if (DirtyBoxes.Count == 0) return;
            DiffWork.Clear();
            DiffWork.AddRange(DirtyBoxes);
            DirtyBoxes.Clear();
            foreach (var box in DiffWork) RunDiffs(box);
            DiffWork.Clear();
        }

        void FlushBoxDiffs(TrackedBox box)
        {
            if (box.Dirty.Count == 0) return;
            DirtyBoxes.Remove(box);
            RunDiffs(box);
        }

        // named players first
        void RunDiffs(TrackedBox box)
        {
            if (box.Dirty.Count == 0) return;
            var work = new List<KeyValuePair<ulong, HashSet<string>>>(box.Dirty);
            box.Dirty.Clear();
            if (!Boxes.ContainsKey(box.Id)) return;
            if (work.Count > 1)
                work.Sort((a, b) => (a.Key == 0 ? 1 : 0).CompareTo(b.Key == 0 ? 1 : 0));
            foreach (var p in work)
            {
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

        void DiffBox(TrackedBox box, ulong actor, HashSet<string> keys)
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

        // machines - inventory is the truth
        void DiffMachine(TrackedBox box, ulong actor, HashSet<string> keys)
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

        void EmitBoxChange(TrackedBox box, ulong actor, string key, int delta, bool ambiguous, List<ulong> uids, bool stack = false)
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
                // world loot
                data.Remove("kind");
                data.Remove("container_id");
                EnqueueEvent("item_taken", "loot", actorId, name, null, data);
            }
        }

        // player storage destroyed
        void OnStorageDeath(BaseCombatEntity entity, HitInfo info)
        {
            var storage = entity as StorageContainer;
            if (storage == null || storage.inventory == null || entity.net == null) return;
            ulong owner = entity.OwnerID;
            if (!IsRealSteamId(owner)) return;
            ulong netId = entity.net.ID.Value;

            TrackedBox tracked;
            if (Boxes.TryGetValue(netId, out tracked))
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
                data["relation"] = "unknown";
            EnqueueEvent("box_destroyed", "loot", attacker?.UserIDString, attacker?.displayName, owner.ToString(), data);

            if (contents.Count == 0) return;

            // loot bag spawns right after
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
                    if (!before.Contains(id) && !DropOrigins.ContainsKey(id)) DropOrigins[id] = origin;
                }
                PruneDropOrigins();
            });
        }

        static List<DroppedItemContainer> NearbyDrops(Vector3 pos)
        {
            var found = new List<DroppedItemContainer>();
            Vis.Entities(pos, 4f, found);
            found.RemoveAll(d => d == null || d.net == null || d.IsDestroyed);
            return found;
        }

        void PruneDropOrigins()
        {
            if (DropOrigins.Count < 200) return;
            var cutoff = DateTime.UtcNow.AddHours(-3);
            foreach (var k in DropOrigins.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                DropOrigins.Remove(k);
        }

        void InspectContainer(PendingCommand cmd)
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
                data["found"] = false;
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

        // dropped items

        void RememberPlayerRemoval(BasePlayer player, Item item)
        {
            if (RecentRemovals.Count > 300)
            {
                var cutoff = DateTime.UtcNow.AddSeconds(-10);
                foreach (var k in RecentRemovals.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                    RecentRemovals.Remove(k);
                if (RecentRemovals.Count > 300) RecentRemovals.Clear();
            }
            RecentRemoval r;
            if (!RecentRemovals.TryGetValue(item.uid.Value, out r))
            {
                r = new RecentRemoval();
                RecentRemovals[item.uid.Value] = r;
            }
            r.Player = player.userID;
            r.Name = player.displayName ?? "";
            r.At = DateTime.UtcNow;
        }

        // only player drops
        void OnItemDropped(Item item, BaseEntity entity)
        {
            if (!config.Categories.Loot || !IsTracked(item)) return;
            if (pendingSplit != null) MatchSplit(item, null);
            RecentRemoval r;
            ulong uid = item.uid.Value;
            if (!RecentRemovals.TryGetValue(uid, out r) || (DateTime.UtcNow - r.At).TotalSeconds > 5) return;
            RecentRemovals.Remove(uid);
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

        void OnItemPickup(Item item, BasePlayer player)
        {
            if (!config.Categories.Loot || player == null || !IsTracked(item)) return;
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

        // locate item

        static Item FindItemIn(ItemContainer container, ulong uid, int depth = 0)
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

        void LocateItem(PendingCommand cmd)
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
                        data["where"] = "ground";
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

        void OnEntityBuilt(Planner planner, GameObject go)
        {
            if (!config.Categories.Entity || planner == null || go == null) return;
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

        void OnStructureUpgraded(BuildingBlock block, BasePlayer player)
        {
            if (!config.Categories.Entity || block == null || player == null) return;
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

        void OnStructureDemolish(DecayEntity entity, BasePlayer player, bool immediate)
        {
            if (!config.Categories.Entity || entity == null || player == null) return;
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
        // origin list from dashboard (PRO)
        readonly HashSet<int> OriginIds = new HashSet<int>();
        string originKey = "";
        bool originHooksOn;

        void SetOriginItems(List<string> shortnames)
        {
            string key = shortnames == null ? "" : string.Join(",", shortnames);
            if (key == originKey) return;
            originKey = key;
            OriginIds.Clear();
            if (shortnames != null)
            {
                foreach (var sn in shortnames)
                {
                    var def = string.IsNullOrEmpty(sn) ? null : ItemManager.FindItemDefinition(sn);
                    if (def != null) OriginIds.Add(def.itemid);
                }
            }
            bool on = OriginIds.Count > 0;
            if (on != originHooksOn)
            {
                originHooksOn = on;
                SetHooks(OriginHooks, on);
                Puts(on ? $"Item origin on ({OriginIds.Count} item types)" : "Item origin off");
            }
            if (!on) pendingSplit = null;
        }

        bool IsOriginItem(Item item)
        {
            return OriginIds.Count > 0 && item != null && item.info != null && item.blueprintTarget == 0
                   && OriginIds.Contains(item.info.itemid);
        }

        bool IsTracked(Item item) => IsSingle(item) || IsOriginItem(item);

        static void NoteStack(Dictionary<string, Dictionary<ulong, int>> map, string key, ulong uid, int amount)
        {
            if (key == null) return;
            Dictionary<ulong, int> ids;
            if (!map.TryGetValue(key, out ids)) map[key] = ids = new Dictionary<ulong, int>();
            ids[uid] = amount;
        }

        static Dictionary<ulong, int> TakeStack(Dictionary<string, Dictionary<ulong, int>> map, string key)
        {
            Dictionary<ulong, int> ids;
            if (!map.TryGetValue(key, out ids)) return null;
            map.Remove(key);
            return ids;
        }

        static List<ulong> StackUids(Dictionary<ulong, int> ids, Dictionary<ulong, int> other)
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

        void EmitLink(string kind, ulong from, ulong to, string key, int amount, ulong actor)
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

        class PendingSplit
        {
            public ulong From;
            public int ItemId;
            public int Amount;
            public string Key;
            public ulong Player;
            public ItemContainer Source;
        }

        PendingSplit pendingSplit;
        Action clearSplit;

        // pre hook, new stack is picked up by TrackItemMove / OnItemDropped
        object OnItemSplit(Item item, int amount)
        {
            if (amount <= 0 || !IsOriginItem(item)) return null;
            var owner = item.GetOwnerPlayer();
            pendingSplit = new PendingSplit
            {
                From = item.uid.Value,
                ItemId = item.info.itemid,
                Amount = amount,
                Key = ItemKey(item),
                Player = owner != null ? owner.userID.Get() : 0UL,
                Source = item.parent
            };
            SetItemAddHook(true);
            if (clearSplit == null) clearSplit = () => pendingSplit = null;
            NextTick(clearSplit);
            return null;
        }

        void MatchSplit(Item item, ItemContainer container)
        {
            var split = pendingSplit;
            if (item.info == null || item.info.itemid != split.ItemId || item.amount != split.Amount || item.uid.Value == split.From) return;
            pendingSplit = null;

            ulong actor = split.Player;
            if (actor == 0 && container != null && container.playerOwner != null) actor = container.playerOwner.userID;
            EmitLink("split", split.From, item.uid.Value, split.Key, split.Amount, actor);

            TrackedBox from, to = null;
            if (split.Source == null || !BoxByContainer.TryGetValue(split.Source.uid.Value, out from) || from.Machine) return;
            if (container != null) BoxByContainer.TryGetValue(container.uid.Value, out to);
            if (to != from) NoteStack(from.StackOut, split.Key, item.uid.Value, item.amount);
        }

        void OnItemStacked(Item destination, Item source, ItemContainer container, int amount = 0)
        {
            if (destination == null || source == null || !IsOriginItem(destination)) return;
            if (amount <= 0) amount = source.amount;
            string key = ItemKey(destination);
            var sourceParent = source.parent;

            ulong actor = 0;
            var p = (container != null ? container.playerOwner : null) ?? (sourceParent != null ? sourceParent.playerOwner : null);
            TrackedBox box;
            if (p != null) actor = p.userID;
            else if (container != null && BoxByContainer.TryGetValue(container.uid.Value, out box) && box.Looters.Count == 1)
                foreach (var k in box.Looters.Keys) actor = k;
            EmitLink("merge", source.uid.Value, destination.uid.Value, key, amount, actor);

            if (container != null && sourceParent != container && BoxByContainer.TryGetValue(container.uid.Value, out box) && !box.Machine)
                NoteStack(box.StackIn, key, source.uid.Value, amount);
            if (sourceParent != null && sourceParent != container && BoxByContainer.TryGetValue(sourceParent.uid.Value, out box) && !box.Machine)
                NoteStack(box.StackOut, key, source.uid.Value, amount);
        }

        void OnItemCraftFinished(ItemCraftTask task, Item item, ItemCrafter crafter)
        {
            if (item == null || item.info == null) return;
            if (!IsOriginItem(item) && !(IsSingle(item) && item.info.category == ItemCategory.Weapon)) return;
            var player = crafter != null ? crafter.owner : null;
            if (player == null || !IsRealSteamId(player.userID)) return;
            EmitLink("craft", 0, item.uid.Value, ItemKey(item), item.amount, player.userID);
        }

        // inventory view

        void InspectPlayer(PendingCommand cmd)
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

        // give: target_username = shortname, duration_seconds = amount
        CmdResult GiveItemTo(PendingCommand cmd)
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

        static bool IsBackpack(Item item) => item != null && item.info != null && item.info.shortname.Contains("backpack");

        Dictionary<string, object> SlotsOf(ItemContainer container)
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
        // trust marks, memory only

        const double RaidActiveMinutes = 30; // no hit for this long = over
        const double RaidMemoryHours = 6;
        const double TrustSlackSeconds = 120; // auth just before the raid

        class BuildingRaidState
        {
            public DateTime First;
            public DateTime Last;
            public readonly HashSet<ulong> Attackers = new HashSet<ulong>();
        }

        class TrustMark
        {
            public DateTime At;
            public bool DuringRaid;
            public bool Raider;
            public ulong TeamId;
        }

        readonly Dictionary<ulong, BuildingRaidState> BuildingRaids = new Dictionary<ulong, BuildingRaidState>();
        readonly Dictionary<PairKey, TrustMark> TcAuth = new Dictionary<PairKey, TrustMark>(); // cupboard + player
        readonly Dictionary<ulong, TrustMark> TeamJoin = new Dictionary<ulong, TrustMark>();
        readonly Dictionary<PairKey, DateTime> DoorLogged = new Dictionary<PairKey, DateTime>(); // door + player

        static readonly HashSet<string> RaidThrowables = new HashSet<string>
        {
            "explosive.timed", "explosive.satchel", "grenade.beancan", "grenade.f1", "grenade.molotov"
        };

        static ulong BuildingIdOf(BaseEntity e)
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

        static ulong NetIdOf(BaseNetworkable e) => e != null && e.net != null ? e.net.ID.Value : 0UL;

        BuildingRaidState ActiveOrRecentRaid(ulong buildingId)
        {
            if (buildingId == 0) return null;
            BuildingRaidState s;
            if (!BuildingRaids.TryGetValue(buildingId, out s)) return null;
            if ((DateTime.UtcNow - s.Last).TotalHours > RaidMemoryHours) return null;
            return s;
        }

        bool IsUnderRaid(ulong buildingId)
        {
            var s = ActiveOrRecentRaid(buildingId);
            return s != null && (DateTime.UtcNow - s.Last).TotalMinutes <= RaidActiveMinutes;
        }

        void MarkBuildingRaided(BaseEntity target, BasePlayer attacker)
        {
            if (attacker == null || attacker.IsNpc || !IsRealSteamId(attacker.userID)) return;
            ulong bid = BuildingIdOf(target);
            if (bid == 0) return;

            var now = DateTime.UtcNow;
            BuildingRaidState s;
            if (!BuildingRaids.TryGetValue(bid, out s) || (now - s.Last).TotalMinutes > RaidActiveMinutes)
            {
                if (BuildingRaids.Count > 2000) PruneTrust();
                s = new BuildingRaidState { First = now };
                BuildingRaids[bid] = s;
            }
            s.Last = now;
            s.Attackers.Add(attacker.userID);
        }

        void PruneTrust()
        {
            var now = DateTime.UtcNow;
            foreach (var k in BuildingRaids.Where(kv => (now - kv.Value.Last).TotalHours > RaidMemoryHours).Select(kv => kv.Key).ToList())
                BuildingRaids.Remove(k);
            foreach (var k in TcAuth.Where(kv => (now - kv.Value.At).TotalHours > 48).Select(kv => kv.Key).ToList())
                TcAuth.Remove(k);
            foreach (var k in DoorLogged.Where(kv => (now - kv.Value).TotalMinutes > 5).Select(kv => kv.Key).ToList())
                DoorLogged.Remove(k);
        }

        // trust only counts from before the raid
        string TrustRelation(BasePlayer player, ulong ownerId, BaseEntity entity, Dictionary<string, object> data)
        {
            Dictionary<string, object> trust;
            string rel = TrustRelation(player, ownerId, entity, out trust);
            if (trust != null && data != null) data["trust"] = trust;
            return rel;
        }

        string TrustRelation(BasePlayer player, ulong ownerId, BaseEntity entity, out Dictionary<string, object> trust)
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
                    if (priv != null) TcAuth.TryGetValue(new PairKey(NetIdOf(priv), player.userID), out mark);
                }
                else
                {
                    TeamJoin.TryGetValue(player.userID, out mark);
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

        Dictionary<string, object> PrivData(BuildingPrivlidge priv)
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

        static string OwnerIdOrNull(BaseEntity e) => e.OwnerID != 0 ? e.OwnerID.ToString() : null;

        void LogTcAuth(BuildingPrivlidge priv, ulong userId, BasePlayer by)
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
            if (TcAuth.Count > 5000) PruneTrust();
            TcAuth[new PairKey(NetIdOf(priv), userId)] = mark;

            if (!config.Categories.Entity) return;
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

        // check on next tick
        void OnCupboardAuthorize(BuildingPrivlidge priv, BasePlayer player)
        {
            if (priv == null || player == null) return;
            ulong uid = player.userID;
            NextTick(() => LogTcAuth(priv, uid, player));
        }

        void OnCupboardAssign(BuildingPrivlidge priv, ulong targetId, BasePlayer by)
        {
            if (priv == null || targetId == 0) return;
            NextTick(() => LogTcAuth(priv, targetId, by));
        }

        void OnCupboardDeauthorize(BuildingPrivlidge priv, BasePlayer player)
        {
            if (!config.Categories.Entity || priv == null || player == null) return;
            TcAuth.Remove(new PairKey(NetIdOf(priv), player.userID));
            EnqueueEvent("tc_deauthorized", "entity", player.UserIDString, player.displayName, OwnerIdOrNull(priv), PrivData(priv));
        }

        void OnCupboardClearList(BuildingPrivlidge priv, BasePlayer player)
        {
            if (!config.Categories.Entity || priv == null || player == null) return;
            ulong tcId = NetIdOf(priv);
            foreach (var k in TcAuth.Keys.Where(k => k.A == tcId).ToList())
                TcAuth.Remove(k);
            var data = PrivData(priv);
            data["during_raid"] = IsUnderRaid(priv.buildingID);
            EnqueueEvent("tc_cleared", "entity", player.UserIDString, player.displayName, OwnerIdOrNull(priv), data);
        }

        Dictionary<string, object> TeamData(RelationshipManager.PlayerTeam team)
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

        static string LeaderOrNull(RelationshipManager.PlayerTeam team) => team.teamLeader != 0 ? team.teamLeader.ToString() : null;

        void OnTeamAcceptInvite(RelationshipManager.PlayerTeam team, BasePlayer player)
        {
            if (team == null || player == null) return;
            ulong teamId = team.teamID;
            NextTick(() =>
            {
                if (player == null || player.currentTeam != teamId) return;
                TeamJoin[player.userID] = new TrustMark { At = DateTime.UtcNow, TeamId = teamId };
                if (!config.Categories.Entity) return;
                EnqueueEvent("team_joined", "entity", player.UserIDString, player.displayName, LeaderOrNull(team), TeamData(team));
            });
        }

        void OnTeamLeave(RelationshipManager.PlayerTeam team, BasePlayer player)
        {
            if (team == null || player == null) return;
            TeamJoin.Remove(player.userID);
            if (!config.Categories.Entity) return;
            EnqueueEvent("team_left", "entity", player.UserIDString, player.displayName, LeaderOrNull(team), TeamData(team));
        }

        void OnTeamKick(RelationshipManager.PlayerTeam team, BasePlayer player, ulong target)
        {
            if (team == null || target == 0) return;
            TeamJoin.Remove(target);
            if (!config.Categories.Entity) return;
            var data = TeamData(team);
            if (player != null)
            {
                data["by_id"] = player.UserIDString;
                data["by_name"] = player.displayName ?? "";
            }
            EnqueueEvent("team_kicked", "entity", target.ToString(), ResolveName(target), LeaderOrNull(team), data);
        }

        static ulong LockOwner(BaseEntity lockOrDoor, out BaseEntity host)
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

        Dictionary<string, object> LockData(BaseEntity lockOrDoor, BaseEntity host, ulong owner)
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

        void LogCodeLock(string type, CodeLock codeLock, BasePlayer player, Action<Dictionary<string, object>> extra)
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

        // code is never logged
        void OnCodeEntered(CodeLock codeLock, BasePlayer player, string code)
        {
            if (!config.Categories.Entity || codeLock == null || player == null) return;
            bool ok = !string.IsNullOrEmpty(code) && code == codeLock.code;
            bool guest = !ok && !string.IsNullOrEmpty(code) && code == codeLock.guestCode;
            LogCodeLock("codelock_entered", codeLock, player, data =>
            {
                data["success"] = ok || guest;
                if (guest) data["guest"] = true;
            });
        }

        void OnCodeChanged(BasePlayer player, CodeLock codeLock, string newCode, bool isGuestCode)
        {
            if (!config.Categories.Entity || codeLock == null || player == null) return;
            LogCodeLock("codelock_changed", codeLock, player, data => data["guest"] = isGuestCode);
        }

        // foreign opens only
        void OnDoorOpened(Door door, BasePlayer player)
        {
            if (!config.Categories.Entity || door == null || player == null || player.IsNpc) return;
            BaseEntity host;
            ulong owner = LockOwner(door, out host);
            if (!IsRealSteamId(owner) || owner == player.userID) return;
            Dictionary<string, object> trust;
            string rel = TrustRelation(player, owner, door, out trust);
            if (rel != "foreign") return;

            var key = new PairKey(NetIdOf(door), player.userID);
            DateTime last;
            if (DoorLogged.TryGetValue(key, out last) && (DateTime.UtcNow - last).TotalSeconds < 60) return;
            if (DoorLogged.Count > 3000) PruneTrust();
            DoorLogged[key] = DateTime.UtcNow;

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

        void LogExplosive(BasePlayer player, string item, string how, Vector3 pos, Item from = null)
        {
            if (!config.Categories.Raid || player == null || player.IsNpc || string.IsNullOrEmpty(item)) return;
            var data = new Dictionary<string, object>
            {
                { "item", item },
                { "how", how },
                { "position", Pos(pos) }
            };
            if (from != null && IsOriginItem(from))
            {
                data["uids"] = new List<string> { from.uid.Value.ToString() };
                data["stack"] = true;
            }
            EnqueueEvent("explosive_used", "raid", player.UserIDString, player.displayName, null, data);
        }

        void OnExplosiveThrown(BasePlayer player, BaseEntity entity, ThrownWeapon item) => LogThrowable(player, entity, item, "thrown");

        void OnExplosiveDropped(BasePlayer player, BaseEntity entity, ThrownWeapon item) => LogThrowable(player, entity, item, "placed");

        void LogThrowable(BasePlayer player, BaseEntity entity, ThrownWeapon item, string how)
        {
            var held = item?.GetItem();
            string sn = held?.info?.shortname;
            if (sn != null && RaidThrowables.Contains(sn))
                LogExplosive(player, sn, how, entity != null ? entity.transform.position : player.transform.position, held);
        }

        void OnRocketLaunched(BasePlayer player, BaseEntity entity)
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

        // death without player attacker
        void AddDeathCause(BasePlayer victim, HitInfo info, Dictionary<string, object> data)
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

            // bled out
            var last = victim.lastAttacker as BasePlayer;
            if (last != null && last != victim && !last.IsNpc && IsRealSteamId(last.userID))
            {
                data["last_attacker_id"] = last.UserIDString;
                data["last_attacker_name"] = last.displayName ?? "";
            }
        }
        #endregion

        #region Anticheat (PRO)
        // Anticheat - antihack violations + shot stats, 30s buckets
        // only while backend says anticheat: true

        const float AcLongRange = 150f; // m
        const float AcWallCheckMax = 100f; // m, bullet drop after that
        const int AcRapidWindow = 10; // shots per fire rate sample

        bool acOn;
        Timer acTimer;

        class AcViolation
        {
            public int Count;
            public float Sum;
            public float Max;
            public Vector3 Position;
        }

        class AcWeapon
        {
            public int Shots;
            public int Hits;
            public int Headshots;
        }

        class AcStats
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

        class ShotTimes
        {
            public ulong Player;
            public readonly float[] Times = new float[AcRapidWindow];
            public int Head;
            public int Count;
        }

        readonly Dictionary<ulong, AcStats> AcData = new Dictionary<ulong, AcStats>();
        readonly Dictionary<ulong, ShotTimes> ShotLog = new Dictionary<ulong, ShotTimes>(); // weapon item uid

        static readonly string[] ViolationNames = new string[64];

        static string ViolationName(AntiHackType type)
        {
            int i = (int)type;
            if (i < 0 || i >= ViolationNames.Length) return type.ToString().ToLowerInvariant();
            return ViolationNames[i] ?? (ViolationNames[i] = type.ToString().ToLowerInvariant());
        }

        int wallMask = -1;
        int AcWallMask => wallMask != -1 ? wallMask : (wallMask = LayerMask.GetMask("Construction", "Terrain", "World"));

        void SetAnticheat(bool enabled)
        {
            if (enabled == acOn) return;
            acOn = enabled;
            SetHooks(AnticheatHooks, enabled);
            acTimer?.Destroy();
            acTimer = null;
            if (enabled)
            {
                acTimer = Every(30f, FlushAnticheat);
                Puts("Anticheat data collection on");
            }
            else
            {
                AcData.Clear();
                ShotLog.Clear();
                Puts("Anticheat data collection off");
            }
        }

        AcStats AcFor(BasePlayer player)
        {
            AcStats s;
            if (!AcData.TryGetValue(player.userID, out s))
            {
                s = new AcStats();
                AcData[player.userID] = s;
            }
            s.Name = player.displayName ?? "";
            return s;
        }

        static bool AcTrack(BasePlayer player) => player != null && !player.IsNpc && IsRealSteamId(player.userID);

        void OnPlayerViolation(BasePlayer player, AntiHackType type, float amount)
        {
            if (!acOn || !AcTrack(player)) return;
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

        void OnWeaponFired(BaseProjectile projectile, BasePlayer player, ItemModProjectile mod, ProtoBuf.ProjectileShoot projectiles)
        {
            if (!acOn || projectile == null || !AcTrack(player)) return;
            var s = AcFor(player);
            int n = projectiles?.projectiles != null ? Math.Max(1, projectiles.projectiles.Count) : 1;
            s.Shots += n;
            var item = projectile.GetItem();
            string sn = item?.info?.shortname ?? projectile.ShortPrefabName ?? "?";
            s.Weapon(sn).Shots += n;

            // fire rate over 10 shots
            float delay = projectile.repeatDelay;
            if (item == null || delay < 0.05f) return;
            ulong pid = player.userID;
            ShotTimes q;
            if (!ShotLog.TryGetValue(item.uid.Value, out q))
            {
                if (ShotLog.Count > 2000) ShotLog.Clear();
                q = new ShotTimes { Player = pid };
                ShotLog[item.uid.Value] = q;
            }
            else if (q.Player != pid)
            {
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

        void OnPlayerAttack(BasePlayer attacker, HitInfo info)
        {
            if (!acOn || info == null || !AcTrack(attacker) || !info.IsProjectile()) return;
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

            // shot through cover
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

        static int AcPing(BasePlayer p)
        {
            try
            {
                if (p == null || p.net == null || p.net.connection == null) return -1;
                return Network.Net.sv.GetAveragePing(p.net.connection);
            }
            catch { return -1; }
        }

        void FlushAnticheat()
        {
            if (!acOn || AcData.Count == 0) return;
            // clear even on exception
            try
            {
                foreach (var kv in AcData) EmitAnticheat(kv.Key, kv.Value);
            }
            finally
            {
                AcData.Clear();
            }
        }

        void EmitAnticheat(ulong steamId, AcStats s)
        {
            string sid = steamId.ToString();
            var online = BasePlayer.FindByID(steamId);

            foreach (var v in s.Violations)
                EnqueueEvent("ac_violation", "anticheat", sid, s.Name, null, new Dictionary<string, object>
                {
                    { "type", v.Key },
                    { "count", v.Value.Count },
                    { "amount_sum", Math.Round(v.Value.Sum, 2) },
                    { "amount_max", Math.Round(v.Value.Max, 2) },
                    { "position", Pos(v.Value.Position) },
                    { "ping", AcPing(online) }
                });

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
        class FarmBag
        {
            public string Name;
            public readonly Dictionary<string, int> Items = new Dictionary<string, int>();
        }

        readonly Dictionary<ulong, FarmBag> FarmBags = new Dictionary<ulong, FarmBag>();

        void RecordFarming(BasePlayer player, string shortname, int amount)
        {
            if (player == null || string.IsNullOrEmpty(shortname) || amount <= 0) return;
            FarmBag bag;
            if (!FarmBags.TryGetValue(player.userID, out bag))
            {
                bag = new FarmBag { Name = player.displayName ?? "" };
                FarmBags[player.userID] = bag;
            }
            int have;
            bag.Items.TryGetValue(shortname, out have);
            bag.Items[shortname] = have + amount;
        }

        void OnDispenserGather(ResourceDispenser dispenser, BaseEntity entity, Item item)
        {
            if (!config.Categories.Farming || item?.info == null) return;
            RecordFarming(entity as BasePlayer, item.info.shortname, item.amount);
        }

        void OnDispenserBonus(ResourceDispenser dispenser, BaseEntity entity, Item item) => OnDispenserGather(dispenser, entity, item);

        void OnCollectiblePickup(CollectibleEntity collectible, BasePlayer player)
        {
            if (!config.Categories.Farming || collectible == null || player == null) return;
            foreach (var itemAmount in collectible.itemList)
            {
                if (itemAmount.itemDef == null || itemAmount.amount <= 0) continue;
                RecordFarming(player, itemAmount.itemDef.shortname, (int)itemAmount.amount);
            }
        }

        void OnGrowableGathered(GrowableEntity growable, Item item, BasePlayer player)
        {
            if (!config.Categories.Farming || item?.info == null || player == null) return;
            RecordFarming(player, item.info.shortname, item.amount);
        }

        void FlushFarmingBuffer()
        {
            if (FarmBags.Count == 0) return;
            try
            {
                foreach (var kv in FarmBags)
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
                FarmBags.Clear();
            }
        }
        #endregion

        #region Admin
        // FullString throws on empty line since june 2026
        static string SafeArgsString(ConsoleSystem.Arg arg)
        {
            if (arg == null) return "";
            try { return arg.FullString.ToString() ?? ""; }
            catch { }
            return arg.Args != null && arg.Args.Length > 0 ? string.Join(" ", arg.Args) : "";
        }

        static string SafeCmdName(ConsoleSystem.Arg arg)
        {
            try { return arg?.cmd?.FullName ?? ""; }
            catch { return ""; }
        }

        void OnServerCommand(ConsoleSystem.Arg arg)
        {
            if (!config.Categories.Admin || arg == null) return;
            var player = arg.Connection?.player as BasePlayer;
            if (player == null || !IsStaff(player)) return;
            EnqueueEvent("admin_command", "admin", player.UserIDString, player.displayName, null,
                new Dictionary<string, object>
                {
                    { "command", SafeCmdName(arg) },
                    { "args", SafeArgsString(arg) }
                });
        }

        void OnPlayerReported(BasePlayer reporter, string targetName, string targetId, string subject, string message, string type)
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
        const string CuiWarnBanner = "SA_WarnBanner";
        const string CuiWarnOverlay = "SA_WarnOverlay";
        const string CuiWarnCard = "SA_WarnCard";
        const string CuiWarnAck = "SA_WarnAckBtn";
        const string CuiWelcomeOverlay = "SA_WelcomeOverlay";
        const string CuiWelcomeCard = "SA_WelcomeCard";
        const string CuiWelcomeAck = "SA_WelcomeAckBtn";
        const string CuiDiscordOverlay = "SA_DiscordOverlay";
        const string CuiDiscordCard = "SA_DiscordCard";

        const string LogoUrl = "https://survivaladmins.aurexion.de/favicon-128.png";

        const string Amber = "0.95 0.55 0.05";
        const string Blurple = "0.345 0.396 0.949";
        const string FontBold = "robotocondensed-bold.ttf";
        const string FontRegular = "robotocondensed-regular.ttf";

        // frozen players
        readonly Dictionary<ulong, Vector3> Frozen = new Dictionary<ulong, Vector3>();
        readonly List<ulong> frozenWork = new List<ulong>();

        static void Panel(CuiElementContainer c, string parent, string color, string min, string max,
            string name = null, bool cursor = false)
        {
            c.Add(new CuiPanel
            {
                Image = { Color = color },
                RectTransform = { AnchorMin = min, AnchorMax = max },
                CursorEnabled = cursor
            }, parent, name);
        }

        static void Label(CuiElementContainer c, string parent, string text, int size, bool bold, TextAnchor align,
            string color, string min, string max, string name = null)
        {
            c.Add(new CuiLabel
            {
                Text = { Text = text, FontSize = size, Font = bold ? FontBold : FontRegular, Align = align, Color = color },
                RectTransform = { AnchorMin = min, AnchorMax = max }
            }, parent, name);
        }

        static void Button(CuiElementContainer c, string parent, string name, string command, string text, int size,
            string min, string max)
        {
            c.Add(new CuiButton
            {
                Button = { Command = command, Color = Amber + " 1" },
                Text = { Text = text, FontSize = size, Font = FontBold, Align = TextAnchor.MiddleCenter, Color = "0.05 0.05 0.05 1" },
                RectTransform = { AnchorMin = min, AnchorMax = max }
            }, parent, name);
        }

        static void Image(CuiElementContainer c, string parent, string name, string url, string min, string max)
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

        static CuiElementContainer Card(string overlay, string card, string accent, string overlayMin,
            string cardMin, string cardMax, bool cursor)
        {
            var c = new CuiElementContainer();
            Panel(c, "Overlay", "0.02 0.03 0.05 0.93", overlayMin, "1 1", overlay, cursor);
            Panel(c, overlay, "0.07 0.07 0.09 1", cardMin, cardMax, card);
            Panel(c, card, accent + " 1", "0 0.965", "1 1");
            Panel(c, card, accent + " 0.3", "0 0", "1 0.008");
            return c;
        }

        static void TextBox(CuiElementContainer c, string card, string name, string accent, string min, string max,
            string barMax, string text, int size, string textMin, string textMax)
        {
            Panel(c, card, "0.11 0.11 0.14 1", min, max, name);
            Panel(c, name, accent + " 0.7", "0 0", barMax);
            Label(c, name, text, size, false, TextAnchor.UpperLeft, "0.9 0.9 0.9 1", textMin, textMax);
        }

        void Freeze(BasePlayer player)
        {
            Frozen[player.userID] = player.transform.position;
            try
            {
                player.PauseSpeedHackDetection();
                player.PauseFlyHackDetection();
            }
            catch { }
        }

        void EnforceFreezePositions()
        {
            if (Frozen.Count == 0) return;
            frozenWork.Clear();
            frozenWork.AddRange(Frozen.Keys);
            foreach (var id in frozenWork)
            {
                var player = BasePlayer.FindByID(id);
                if (player == null || !player.IsConnected)
                {
                    Frozen.Remove(id);
                    HardWarns.Remove(id);
                    continue;
                }

                Vector3 frozenPos;
                if (!Frozen.TryGetValue(id, out frozenPos)
                    || Vector3.Distance(player.transform.position, frozenPos) <= 0.5f) continue;
                player.MovePosition(frozenPos);
                player.SendNetworkUpdateImmediate();
                try { player.ClientRPC(RpcTarget.Player("ForcePositionTo", player), frozenPos); }
                catch { }
            }
        }
        #endregion

        #region Warnings
        // steam id, command id
        readonly Dictionary<ulong, string> HardWarns = new Dictionary<ulong, string>();

        // soft warn, 20s banner
        void ShowSoftWarnBanner(BasePlayer player, string message)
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

        void ShowGlobalWarnBanner(string message)
        {
            foreach (var player in BasePlayer.activePlayerList)
                if (player != null && !player.IsNpc) ShowSoftWarnBanner(player, message);
        }

        // hard warn, frozen, button after 10s
        void ShowHardWarnModal(BasePlayer player, string message, string commandId)
        {
            if (player == null) return;
            CleanupPlayerWarning(player.userID);
            HardWarns[player.userID] = commandId;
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
                if (player == null || !player.IsConnected || !HardWarns.ContainsKey(player.userID)) return;
                CuiHelper.DestroyUi(player, CuiWarnAck);
                var btn = new CuiElementContainer();
                Button(btn, CuiWarnCard, CuiWarnAck, $"sa.warn.ack {commandId}", "I HAVE READ AND UNDERSTOOD THIS WARNING", 11, "0.15 0.07", "0.85 0.2");
                CuiHelper.AddUi(player, btn);
            });

            Puts($"Hard warn shown to {playerName} ({player.UserIDString}), command {commandId}");
        }

        void CleanupPlayerWarning(ulong playerId)
        {
            Frozen.Remove(playerId);
            HardWarns.Remove(playerId);

            var player = BasePlayer.FindByID(playerId);
            if (player != null && player.IsConnected)
            {
                CuiHelper.DestroyUi(player, CuiWarnBanner);
                CuiHelper.DestroyUi(player, CuiWarnOverlay);
            }
        }

        [ConsoleCommand("sa.warn.ack")]
        void CcWarnAck(ConsoleSystem.Arg arg)
        {
            var player = arg.Connection?.player as BasePlayer;
            if (player == null) return;
            string commandId = arg.GetString(0);
            if (string.IsNullOrEmpty(commandId)) return;

            string shownId;
            if (!HardWarns.TryGetValue(player.userID, out shownId) || shownId != commandId)
            {
                Puts($"Warn ack from {player.displayName} does not match: expected {shownId}, got {commandId}");
                return;
            }

            Puts($"{player.displayName} acknowledged hard warning {commandId}");
            CleanupPlayerWarning(player.userID);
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
        WelcomeConfig welcomeCfg;

        readonly HashSet<ulong> WelcomeOpen = new HashSet<ulong>();

        // steam id, command id
        readonly Dictionary<ulong, string> WelcomeTests = new Dictionary<ulong, string>();

        readonly HashSet<ulong> WelcomeSeen = new HashSet<ulong>();
        const string WelcomeDataFile = "SurvivalAdminsWelcome";

        // commandId null = real first join, set = dashboard test
        void ShowWelcomeScreen(BasePlayer player, WelcomeConfig cfg, string commandId)
        {
            if (player == null || cfg == null) return;

            CleanupWelcome(player.userID);
            WelcomeOpen.Add(player.userID);
            if (commandId != null) WelcomeTests[player.userID] = commandId;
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

        void CleanupWelcome(ulong playerId)
        {
            bool wasActive = WelcomeOpen.Remove(playerId);
            WelcomeTests.Remove(playerId);
            if (wasActive && !HardWarns.ContainsKey(playerId))
                Frozen.Remove(playerId);

            var player = BasePlayer.FindByID(playerId);
            if (player != null && player.IsConnected)
                CuiHelper.DestroyUi(player, CuiWelcomeOverlay);
        }

        // token has to match
        [ConsoleCommand("sa.welcome.ack")]
        void CcWelcomeAck(ConsoleSystem.Arg arg)
        {
            var player = arg.Connection?.player as BasePlayer;
            if (player == null || !WelcomeOpen.Contains(player.userID)) return;

            string token = arg.GetString(0);
            string testId;
            bool isTest = WelcomeTests.TryGetValue(player.userID, out testId);
            if (isTest ? token != testId : !string.IsNullOrEmpty(token) && token != "organic") return;

            CleanupWelcome(player.userID);
            if (isTest)
            {
                ConfirmCommands(new List<string> { testId }, $"welcome test {testId}");
                Puts($"{player.displayName} acknowledged the welcome test {testId}");
                return;
            }
            WelcomeSeen.Add(player.userID);
            SaveWelcomeSeen();
            Puts($"{player.displayName} acknowledged the welcome screen");
        }

        void LoadWelcomeSeen()
        {
            try
            {
                var stored = Interface.Oxide.DataFileSystem.ReadObject<WelcomeFile>(WelcomeDataFile);
                LoadIds(WelcomeSeen, stored?.Seen);
                Puts($"Loaded {WelcomeSeen.Count} welcome acknowledgement(s)");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the welcome list: {ex.Message}");
            }
        }

        void SaveWelcomeSeen()
        {
            try { Interface.Oxide.DataFileSystem.WriteObject(WelcomeDataFile, new WelcomeFile { Seen = IdStrings(WelcomeSeen) }); }
            catch (Exception ex) { PrintWarning($"Could not save the welcome list: {ex.Message}"); }
        }

        static void LoadIds(HashSet<ulong> into, List<string> ids)
        {
            into.Clear();
            if (ids == null) return;
            foreach (var s in ids)
            {
                ulong id;
                if (ulong.TryParse(s, out id)) into.Add(id);
            }
        }

        static List<string> IdStrings(IEnumerable<ulong> ids)
        {
            var list = new List<string>();
            foreach (var id in ids) list.Add(id.ToString());
            return list;
        }
        #endregion

        #region Discord gate (PRO)
        DiscordGateConfig gateCfg;

        bool GateOn => gateCfg != null && gateCfg.Enabled && !string.IsNullOrEmpty(gateCfg.InviteUrl);

        readonly HashSet<ulong> GateOpen = new HashSet<ulong>();

        readonly HashSet<ulong> LinkedIds = new HashSet<ulong>();
        const string LinkedDataFile = "SurvivalAdminsDiscordLinked";

        class GateStrings
        {
            public string Title;
            public string Body; // {0} = invite
            public string ChatIntro;
            public string ChatLink;
            public string ChatSteps;
            public string ScanHint;
        }

        // no / nb / nn -> nb, rest english
        static readonly Dictionary<string, GateStrings> GateTexts = new Dictionary<string, GateStrings>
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

        GateStrings GateTextsFor(BasePlayer player)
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

        void TryShowDiscordGate(BasePlayer player)
        {
            if (player == null) return;
            var pid = player.userID;
            if (LinkedIds.Contains(pid)) return;

            // network error = unlinked
            CheckDiscordLinked(player.UserIDString, linked =>
            {
                if (linked)
                {
                    LinkedIds.Add(pid);
                    SaveDiscordLinked();
                    return;
                }
                timer.Once(5.0f, () =>
                {
                    var p = BasePlayer.FindByID(pid);
                    if (p != null && p.IsConnected && GateOn && !LinkedIds.Contains(pid) && !GateOpen.Contains(pid))
                        ShowDiscordGate(p, gateCfg.InviteUrl);
                });
            });
        }

        void CheckDiscordLinked(string steamId, Action<bool> onResult)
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

        void ShowDiscordGate(BasePlayer player, string invite)
        {
            if (player == null || string.IsNullOrEmpty(invite)) return;

            CleanupDiscordGate(player.userID);
            GateOpen.Add(player.userID);
            Freeze(player);

            var s = GateTextsFor(player);

            string qrUrl = "https://api.qrserver.com/v1/create-qr-code/?size=300x300&margin=10&data=" + Uri.EscapeDataString(invite);

            // no CursorEnabled, chat has to work for /salink
            var c = Card(CuiDiscordOverlay, CuiDiscordCard, Blurple, "0 0.3", "0.27 0.37", "0.73 0.97", false);
            Image(c, CuiDiscordCard, "SA_DiscordLogo", LogoUrl, "0.05 0.9", "0.1 0.955");
            Label(c, CuiDiscordCard, "SurvivalAdmins", 13, true, TextAnchor.MiddleLeft, Blurple + " 1", "0.115 0.9", "0.7 0.955");
            Panel(c, CuiDiscordCard, "0.2 0.2 0.25 1", "0.04 0.88", "0.96 0.888");
            Label(c, CuiDiscordCard, s.Title, 21, true, TextAnchor.MiddleLeft, "1 1 1 1", "0.05 0.78", "0.95 0.87");
            TextBox(c, CuiDiscordCard, "SA_DiscordBody", Blurple, "0.04 0.07", "0.58 0.76", "0.02 1",
                string.Format(s.Body, invite), 12, "0.05 0.03", "0.97 0.97");
            Panel(c, CuiDiscordCard, "1 1 1 1", "0.62 0.20", "0.95 0.62", "SA_DiscordQrBg");
            Image(c, "SA_DiscordQrBg", "SA_DiscordQr", qrUrl, "0.07 0.07", "0.93 0.93");
            Label(c, CuiDiscordCard, s.ScanHint, 12, true, TextAnchor.MiddleCenter, Blurple + " 1", "0.60 0.1", "0.97 0.18");
            CuiHelper.AddUi(player, c);

            // url has to stand alone to be clickable
            if (player.IsConnected)
            {
                player.ChatMessage($"[SurvivalAdmins] {s.ChatIntro}");
                player.ChatMessage($"[SurvivalAdmins] {s.ChatLink}:");
                player.ChatMessage(invite);
                player.ChatMessage($"[SurvivalAdmins] {s.ChatSteps}");
            }

            Puts($"Discord gate shown to {player.displayName} ({player.UserIDString})");
        }

        void CleanupDiscordGate(ulong playerId)
        {
            bool wasActive = GateOpen.Remove(playerId);
            if (wasActive && !HardWarns.ContainsKey(playerId) && !WelcomeOpen.Contains(playerId))
                Frozen.Remove(playerId);

            var player = BasePlayer.FindByID(playerId);
            if (player != null && player.IsConnected)
                CuiHelper.DestroyUi(player, CuiDiscordOverlay);
        }

        void LoadDiscordLinked()
        {
            try
            {
                var stored = Interface.Oxide.DataFileSystem.ReadObject<LinkedFile>(LinkedDataFile);
                LoadIds(LinkedIds, stored?.Linked);
                Puts($"Loaded {LinkedIds.Count} discord link(s)");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the discord link list: {ex.Message}");
            }
        }

        void SaveDiscordLinked()
        {
            try { Interface.Oxide.DataFileSystem.WriteObject(LinkedDataFile, new LinkedFile { Linked = IdStrings(LinkedIds) }); }
            catch (Exception ex) { PrintWarning($"Could not save the discord link list: {ex.Message}"); }
        }

        [ChatCommand("salink")]
        void CmdSaLink(BasePlayer player, string command, string[] args)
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
                    LinkedIds.Add(player.userID);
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
        // attacker + base owner
        class RaidBucket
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

        readonly Dictionary<PairKey, RaidBucket> Raids = new Dictionary<PairKey, RaidBucket>();
        readonly List<PairKey> staleKeys = new List<PairKey>();

        // owner cache, 1 min
        class OwnerCacheEntry
        {
            public ulong Owner;
            public DateTime At;
        }

        readonly Dictionary<ulong, OwnerCacheEntry> OwnerCache = new Dictionary<ulong, OwnerCacheEntry>();

        // OwnerID first, it's cheap
        static bool IsStructuralTarget(BaseCombatEntity entity)
        {
            if (entity == null) return false;
            if (entity.OwnerID == 0)
                return entity is BuildingBlock || entity is Door || entity is BuildingPrivlidge;
            // no animals
            return !(entity is BasePlayer) && !(entity is BaseNpc) && !(entity is Rust.Ai.Gen2.BaseNPC2);
        }

        // victim = cupboard owner
        ulong ResolveVictimOwner(BaseCombatEntity entity)
        {
            if (entity == null) return 0;
            ulong key = entity.net != null ? entity.net.ID.Value : 0;
            OwnerCacheEntry c;
            if (key != 0 && OwnerCache.TryGetValue(key, out c) && (DateTime.UtcNow - c.At).TotalSeconds < 60)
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
                if (OwnerCache.Count > 5000) OwnerCache.Clear();
                OwnerCache[key] = new OwnerCacheEntry { Owner = owner, At = DateTime.UtcNow };
            }
            return owner;
        }

        // collapse after raid, 20s / 60m
        void TryAttributeCollapse(BaseCombatEntity entity)
        {
            if (entity == null || entity.net == null || Raids.Count == 0) return;
            ulong victim = ResolveVictimOwner(entity);
            var pos = entity.transform.position;
            RaidBucket best = null;
            foreach (var b in Raids.Values)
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

        static bool IsExplosiveDamage(HitInfo info)
        {
            if (info?.damageTypes == null) return false;
            var major = info.damageTypes.GetMajorityDamageType();
            return major == Rust.DamageType.Explosion
                || major == Rust.DamageType.Heat
                || major == Rust.DamageType.AntiVehicle;
        }

        void RecordRaidDamage(BasePlayer attacker, BaseCombatEntity target, HitInfo info, bool destroyed)
        {
            ulong victimId = ResolveVictimOwner(target);
            var key = new PairKey(attacker.userID, victimId);

            RaidBucket b;
            if (!Raids.TryGetValue(key, out b))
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
                Raids[key] = b;
            }
            b.LastHitAt = DateTime.UtcNow;
            b.LastHitPosition = target.transform.position;
            b.StructuresDamaged++;
            if (destroyed) b.StructuresDestroyed++;

            Bump(b.StructuresByType, target.ShortPrefabName ?? "unknown");
            Bump(b.Explosives, WeaponPrefab(info) ?? "unknown");
        }

        static void Bump(Dictionary<string, int> counts, string key)
        {
            int have;
            counts.TryGetValue(key, out have);
            counts[key] = have + 1;
        }

        void FlushStaleRaids()
        {
            if (Raids.Count == 0) return;
            var cutoff = DateTime.UtcNow.AddSeconds(-config.RaidAggregationSeconds);
            staleKeys.Clear();
            foreach (var kv in Raids)
                if (kv.Value.LastHitAt < cutoff) staleKeys.Add(kv.Key);
            foreach (var key in staleKeys)
            {
                EmitRaid(Raids[key]);
                Raids.Remove(key);
            }
            staleKeys.Clear();
        }

        void FlushAllRaids()
        {
            foreach (var b in Raids.Values) EmitRaid(b);
            Raids.Clear();
        }

        void EmitRaid(RaidBucket b)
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
        // attacker + entity
        class EntityDamageState
        {
            public PairKey Key;
            public string AttackerId;
            public string AttackerName;
            public ulong EntityNetId;
            public string EntityPrefab;
            public string BuildingGrade; // twig / wood / stone / metal / hqm or ""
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

        readonly Dictionary<PairKey, EntityDamageState> EntityDamage = new Dictionary<PairKey, EntityDamageState>();
        readonly Dictionary<ulong, EntityDamageState> LastHit = new Dictionary<ulong, EntityDamageState>();

        const int DestroyedDedupCap = 5000;
        readonly HashSet<ulong> Destroyed = new HashSet<ulong>();
        readonly Queue<ulong> DestroyedOrder = new Queue<ulong>();

        static bool IsSelfOrTeammate(BasePlayer attacker, BaseCombatEntity target) =>
            attacker != null && target != null && IsSelfOrTeammate(attacker, target.OwnerID);

        static bool IsSelfOrTeammate(BasePlayer attacker, ulong ownerId)
        {
            if (attacker == null || ownerId == 0) return false;
            if (ownerId == attacker.userID) return true;
            ulong teamId = attacker.currentTeam;
            if (teamId == 0UL) return false;
            var team = RelationshipManager.ServerInstance?.FindTeam(teamId);
            return team != null && team.members != null && team.members.Contains(ownerId);
        }

        static string GetBuildingGrade(BaseCombatEntity entity)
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

        static PairKey EntityKey(BasePlayer attacker, BaseCombatEntity entity) => new PairKey(attacker.userID, entity.net.ID.Value);

        static readonly string[] DamageNames = new string[64];

        static string DamageName(Rust.DamageType type)
        {
            int i = (int)type;
            if (i < 0 || i >= DamageNames.Length) return type.ToString().ToLowerInvariant();
            return DamageNames[i] ?? (DamageNames[i] = type.ToString().ToLowerInvariant());
        }

        void RecordEntityDamage(BasePlayer attacker, BaseCombatEntity target, HitInfo info, bool destroyed)
        {
            var key = EntityKey(attacker, target);

            EntityDamageState s;
            if (!EntityDamage.TryGetValue(key, out s))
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
                EntityDamage[key] = s;
                SetKillHook(true);
            }
            LastHit[s.EntityNetId] = s;

            s.LastHitAt = DateTime.UtcNow;
            s.HitCount++;
            var types = info?.damageTypes;
            s.TotalDamage += types != null ? types.Total() : 0f;
            Bump(s.DamageTypes, types != null ? DamageName(types.GetMajorityDamageType()) : "unknown");
            Bump(s.Weapons, WeaponPrefab(info) ?? "unknown");

            if (destroyed && MarkDestroyed(s.EntityNetId))
                EmitEntity(s, true);
        }

        // false = other hook was faster
        bool MarkDestroyed(ulong entityNetId)
        {
            if (!Destroyed.Add(entityNetId)) return false;
            DestroyedOrder.Enqueue(entityNetId);
            while (DestroyedOrder.Count > DestroyedDedupCap)
                Destroyed.Remove(DestroyedOrder.Dequeue());
            return true;
        }

        void FlushStaleEntityDamage()
        {
            if (EntityDamage.Count == 0) return;
            var cutoff = DateTime.UtcNow.AddSeconds(-config.RaidAggregationSeconds);
            staleKeys.Clear();
            foreach (var kv in EntityDamage)
                if (kv.Value.LastHitAt < cutoff) staleKeys.Add(kv.Key);
            foreach (var key in staleKeys)
            {
                EmitEntity(EntityDamage[key], false);
                DropEntityBucket(key);
            }
            staleKeys.Clear();
        }

        void DropEntityBucket(PairKey key)
        {
            EntityDamageState s;
            if (!EntityDamage.TryGetValue(key, out s)) return;
            EntityDamage.Remove(key);
            EntityDamageState last;
            if (LastHit.TryGetValue(s.EntityNetId, out last) && last == s)
                LastHit.Remove(s.EntityNetId);
        }

        void FlushAllEntityDamage()
        {
            foreach (var s in EntityDamage.Values) EmitEntity(s, false);
            EntityDamage.Clear();
            LastHit.Clear();
        }

        void EmitEntity(EntityDamageState s, bool destroyed)
        {
            // skip small damage-only buckets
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

        void Housekeeping()
        {
            FlushStaleRaids();
            FlushStaleEntityDamage();
            if (killHookOn && EntityDamage.Count == 0) SetKillHook(false);
            if (addHookOn && Boxes.Count == 0 && pendingSplit == null) SetItemAddHook(false);
        }

        [ConsoleCommand("sa.raidstatus")]
        void CcRaidStatus(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null && !arg.IsAdmin) return;
            var sb = new StringBuilder();
            sb.AppendLine("Raid status:");
            sb.AppendLine($"  category enabled:    {config.Categories.Raid}");
            sb.AppendLine($"  open raid buckets:   {Raids.Count}");
            sb.AppendLine($"  open entity buckets: {EntityDamage.Count}");
            sb.AppendLine($"  destroyed dedup:     {Destroyed.Count} entries");
            sb.AppendLine($"  event buffer:        {EventBuffer.Count} pending ({dropped} dropped)");
            sb.AppendLine($"  flush in flight:     {flushBusy}");
            sb.AppendLine($"  hooks: kill {(killHookOn ? "on" : "off")}, item add {(addHookOn ? "on" : "off")}, anticheat {(acOn ? "on" : "off")}");
            if (EntityDamage.Count > 0)
            {
                sb.AppendLine("  recent entities:");
                foreach (var s in EntityDamage.Values.Take(5))
                    sb.AppendLine($"    {s.AttackerName} on {s.EntityPrefab} ({s.HitCount} hits, {s.TotalDamage:F0} dmg, victim {s.VictimOwnerName})");
            }
            arg.ReplyWith(sb.ToString().TrimEnd());
        }

        // sa.raidtest - fake entity_destroyed
        [ConsoleCommand("sa.raidtest")]
        void CcRaidTest(ConsoleSystem.Arg arg)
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
        const int MaxBufferedEvents = 10000;

        readonly List<QueuedEvent> EventBuffer = new List<QueuedEvent>();
        int dropped;
        DateTime droppedWarn = DateTime.MinValue;
        bool flushBusy;
        int flushFails;

        void EnqueueEvent(string eventType, string category, string steamId, string username, string targetId,
            Dictionary<string, object> data)
        {
            if (!configured) return;

            data = data ?? new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(username) && !data.ContainsKey("username"))
                data["username"] = username;

            if (EventBuffer.Count >= MaxBufferedEvents)
            {
                int drop = MaxBufferedEvents / 10;
                EventBuffer.RemoveRange(0, drop);
                dropped += drop;
                if ((DateTime.UtcNow - droppedWarn).TotalSeconds > 60)
                {
                    droppedWarn = DateTime.UtcNow;
                    PrintWarning($"Event buffer full ({MaxBufferedEvents}), dropped the oldest events ({dropped} so far)");
                }
            }

            EventBuffer.Add(new QueuedEvent
            {
                At = Iso(DateTime.UtcNow),
                Type = eventType,
                Category = category,
                SteamId = steamId,
                TargetId = targetId,
                Data = data
            });
        }

        void FlushBuffer(bool force)
        {
            if (flushBusy && !force) return;
            do
            {
                if (EventBuffer.Count == 0) return;
                int take = Math.Min(EventBuffer.Count, config.FlushMaxBatch);
                var batch = EventBuffer.GetRange(0, take);
                EventBuffer.RemoveRange(0, take);
                SendBatch(batch);
            } while (force);
        }

        void SendBatch(List<QueuedEvent> batch)
        {
            string body = JsonConvert.SerializeObject(new Dictionary<string, object> { { "events", batch } });
            flushBusy = true;
            Post("/ingest", body, 15f, (code, _) =>
            {
                flushBusy = false;
                if (code >= 200 && code < 300)
                {
                    flushFails = 0;
                    return;
                }

                flushFails++;
                if (EventBuffer.Count + batch.Count <= MaxBufferedEvents)
                    EventBuffer.InsertRange(0, batch);
                else
                {
                    dropped += batch.Count;
                    if (flushFails <= 3)
                        PrintWarning($"Buffer overflow, dropping {batch.Count} events");
                }
                if (flushFails <= 3 || flushFails % 30 == 0)
                    PrintWarning($"Ingest failed: HTTP {code}, {batch.Count} events queued again (fails: {flushFails})");
            });
        }

        void Post(string path, string body, float timeout, Action<int, string> done) => Send(RequestMethod.POST, path, body, timeout, done);

        // callback runs exactly once
        void Send(RequestMethod method, string path, string body, float timeout, Action<int, string> done)
        {
            bool answered = false;
            Action<int, string> finish = (code, response) =>
            {
                if (answered) return;
                answered = true;
                try { done?.Invoke(code, response); }
                catch (Exception ex) { WarnOnce("answer " + path, $"Handling the answer from {path} failed: {ex}"); }
            };

            if (!configured || string.IsNullOrEmpty(config.ApiBaseUrl))
            {
                finish(0, null);
                return;
            }

            body = body ?? "";
            string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var headers = new Dictionary<string, string>();
            if (method == RequestMethod.POST) headers["Content-Type"] = "application/json";
            headers["X-SurvivalAdmins-Timestamp"] = timestamp;
            headers["X-SurvivalAdmins-Server"] = config.ServerCode;
            headers["X-SurvivalAdmins-Signature"] = Sign(config.SharedSecret, timestamp, config.ServerCode, body);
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

        static string Sign(string secret, string timestamp, string serverCode, string body)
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

        readonly Dictionary<string, float> Warned = new Dictionary<string, float>();

        void WarnOnce(string key, string message)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            float last;
            if (Warned.TryGetValue(key, out last) && now - last < 60f) return;
            Warned[key] = now;
            PrintWarning(message);
        }
        #endregion

        #region Admin list + map info
        // every 15s, sent on change (or every 10 min)
        string adminSig; // null = not synced yet
        DateTime adminSyncAt = DateTime.MinValue;

        void SyncAdminList(bool force)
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
            bool changed = signature != adminSig;
            bool stale = (DateTime.UtcNow - adminSyncAt).TotalMinutes >= 10;
            if (!force && !changed && !stale) return;

            adminSig = signature;
            adminSyncAt = DateTime.UtcNow;
            bool logIt = force || changed;

            Post("/admin-list", JsonConvert.SerializeObject(new Dictionary<string, object> { { "admins", admins } }), 10f, (code, _) =>
            {
                if (code < 200 || code >= 300)
                {
                    adminSig = null;
                    PrintWarning($"Admin list sync failed: HTTP {code}");
                }
                else if (logIt)
                    Puts($"Synced {admins.Count} admins.");
            });
        }

        void AddAdminEntry(List<Dictionary<string, string>> list, StringBuilder sig, ServerUsers.User u, string role)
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

        void SyncMapInfo()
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
        // Map render - rustmaps doesn't do maps under 6000

        const string MapDataFile = "SurvivalAdminsMap";
        bool rendering;

        string MapFingerprint() => ComputeWipeId() + ":" + Mathf.Clamp(config.MapRenderResolution, 256, 8192) + ":" + config.ServerCode;

        void ScheduleMapRender()
        {
            if (!config.MapRenderEnabled) return;
            timer.Once(5f, () => StartMapRender(false));
        }

        [ConsoleCommand("sa.rendermap")]
        void CcRenderMap(ConsoleSystem.Arg arg)
        {
            if (arg?.Connection != null) return;
            Puts("Map render requested by hand.");
            StartMapRender(true);
        }

        void StartMapRender(bool force)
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
            if (rendering)
            {
                Puts("A map render is already running.");
                return;
            }
            if (TerrainMeta.HeightMap == null)
            {
                PrintWarning("Terrain is not ready, skipping the map render.");
                return;
            }
            rendering = true;
            try
            {
                ServerMgr.Instance.StartCoroutine(RenderMapCoroutine());
            }
            catch (Exception ex)
            {
                rendering = false;
                PrintWarning($"Could not start the map render: {ex.Message}");
            }
        }

        IEnumerator RenderMapCoroutine()
        {
            int res = Mathf.Clamp(config.MapRenderResolution, 256, 8192);
            float budgetMs = Mathf.Clamp(config.MapRenderMsPerFrame, 1f, 50f);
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
                rendering = false;
                yield break;
            }

            var row = new Color32[res];
            var t0 = DateTime.UtcNow;
            var frame = System.Diagnostics.Stopwatch.StartNew();

            for (int py = 0; py < res; py++)
            {
                // north at the top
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

                    if ((px & 255) == 255 && frame.ElapsedTicks >= budgetTicks)
                    {
                        yield return null;
                        if (unloading)
                        {
                            try { UnityEngine.Object.Destroy(tex); } catch { }
                            rendering = false;
                            yield break;
                        }
                        frame.Reset();
                        frame.Start();
                    }
                }

                try
                {
                    tex.SetPixels32(0, res - 1 - py, res, 1, row);
                }
                catch (Exception ex)
                {
                    PrintWarning($"Could not write map row {py}: {ex.Message}");
                    try { UnityEngine.Object.Destroy(tex); } catch { }
                    rendering = false;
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
                rendering = false;
                yield break;
            }

            Puts($"Map rendered in {(DateTime.UtcNow - t0).TotalSeconds:0.0}s ({png.Length / 1024}KB), uploading...");
            UploadMapPng(png);
            rendering = false;
        }

        Color32 SampleTerrain(float worldX, float worldZ)
        {
            var pos = new Vector3(worldX, 0f, worldZ);

            float ground = TerrainMeta.HeightMap.GetHeight(pos);
            float water = TerrainMeta.WaterMap != null ? TerrainMeta.WaterMap.GetHeight(pos) : 0f;

            // water
            float seaLevel = 0f;
            bool isOcean = ground < seaLevel - 0.2f && water < ground + 0.5f;
            if (water > ground + 0.5f || isOcean)
            {
                float surf = isOcean ? seaLevel : water;
                float depth = Mathf.Clamp01((surf - ground) / 40f);
                return new Color32((byte)Mathf.Lerp(46, 12, depth), (byte)Mathf.Lerp(120, 34, depth), (byte)Mathf.Lerp(150, 78, depth), 255);
            }

            Color col = ApplyBiomeTint(pos, SplatColour(pos));

            // roads, rails, rivers
            int topo = 0;
            try { topo = TerrainMeta.TopologyMap.GetTopology(pos); } catch { }
            if ((topo & (int)TerrainTopology.Enum.Road) != 0 || (topo & (int)TerrainTopology.Enum.Rail) != 0)
                col = Color.Lerp(col, new Color(0.30f, 0.28f, 0.26f), 0.7f);
            else if ((topo & (int)TerrainTopology.Enum.River) != 0)
                col = Color.Lerp(col, new Color(0.18f, 0.47f, 0.59f), 0.6f);

            // hillshade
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

        Color SplatColour(Vector3 pos)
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

        Color ApplyBiomeTint(Vector3 pos, Color c)
        {
            int biome = 0;
            try { biome = TerrainMeta.BiomeMap.GetBiomeMaxType(pos); } catch { }

            if ((biome & (int)TerrainBiome.Enum.Arctic) != 0) return Color.Lerp(c, new Color(0.92f, 0.94f, 0.97f), 0.55f);
            if ((biome & (int)TerrainBiome.Enum.Tundra) != 0) return Color.Lerp(c, new Color(0.55f, 0.60f, 0.45f), 0.35f);
            if ((biome & (int)TerrainBiome.Enum.Arid) != 0)   return Color.Lerp(c, new Color(0.80f, 0.70f, 0.42f), 0.35f);
            return c;
        }

        void UploadMapPng(byte[] png)
        {
            string b64;
            try { b64 = Convert.ToBase64String(png); }
            catch (Exception ex)
            {
                PrintWarning($"Base64 encoding the map failed: {ex.Message}");
                return;
            }

            // built by hand, png can be 10+ MB
            string payload = string.Concat(
                "{\"png_base64\":\"", b64,
                "\",\"seed\":\"", World.Seed.ToString(),
                "\",\"size\":", ((int)World.Size).ToString(),
                ",\"resolution\":", Mathf.Clamp(config.MapRenderResolution, 256, 8192).ToString(),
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
        // wipe fingerprint: seed, size, save time
        const string WipeDataFile = "SurvivalAdminsWipe";
        bool newSave;
        DateTime wipeTime;

        // 10 min tolerance
        static bool SameSaveTime(DateTime a, DateTime b) => Math.Abs((a.ToUniversalTime() - b.ToUniversalTime()).TotalMinutes) < 10;

        void OnNewSave(string filename)
        {
            newSave = true;
            Puts("OnNewSave fired, fresh map this boot.");
        }

        void CheckWipe()
        {
            try
            {
                uint seed = World.Seed;
                uint size = World.Size;
                DateTime saveCreated = SaveRestore.SaveCreatedTime;
                wipeTime = saveCreated;

                WipeFingerprint stored = null;
                try { stored = Interface.Oxide.DataFileSystem.ReadObject<WipeFingerprint>(WipeDataFile); }
                catch { }

                bool hasStored = stored != null && stored.SaveCreatedUtc != default(DateTime);
                var current = new WipeFingerprint { Seed = seed, Size = size, SaveCreatedUtc = saveCreated };

                if (!hasStored)
                {
                    Interface.Oxide.DataFileSystem.WriteObject(WipeDataFile, current);
                    if (newSave) SendWipeEvent("map", seed, size, null, true);
                    else Puts($"Wipe baseline recorded (seed {seed}, size {size}).");
                    return;
                }

                bool seedChanged = stored.Seed != seed;
                bool sizeChanged = stored.Size != size;
                bool saveChanged = !SameSaveTime(stored.SaveCreatedUtc, saveCreated);
                if (!seedChanged && !sizeChanged && !saveChanged && !newSave)
                {
                    wipeTime = stored.SaveCreatedUtc; // keep first value
                    return;
                }

                SendWipeEvent(seedChanged ? "map_seed" : "map", seed, size, stored, newSave);
                Interface.Oxide.DataFileSystem.WriteObject(WipeDataFile, current);
            }
            catch (Exception ex)
            {
                PrintWarning($"Wipe check failed, carrying on: {ex.Message}");
            }
        }

        void SendWipeEvent(string wipeType, uint seed, uint size, WipeFingerprint prev, bool fromNewSaveHook)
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
            try { FlushBuffer(false); }
            catch { /* the flush timer sends it */ }
        }
        #endregion

        #region Starter kit (PRO)
        // starter kit, once per wipe
        const string KitDataFile = "SurvivalAdminsKitGranted";
        StarterKitConfig kitCfg;
        string wipeId = "";
        readonly HashSet<ulong> KitGiven = new HashSet<ulong>();
        readonly HashSet<ulong> KitPending = new HashSet<ulong>();

        string ComputeWipeId()
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}",
                World.Seed, World.Size,
                (wipeTime != default(DateTime) ? wipeTime : SaveRestore.SaveCreatedTime).ToUniversalTime().Ticks);
        }

        void LoadKitGranted()
        {
            try
            {
                wipeId = ComputeWipeId();
                KitGrantedFile stored = null;
                try { stored = Interface.Oxide.DataFileSystem.ReadObject<KitGrantedFile>(KitDataFile); }
                catch { }

                KitGiven.Clear();
                if (stored == null || stored.WipeId != wipeId)
                {
                    SaveKitGranted();
                    Puts("Starter kit grants reset for a new wipe.");
                    return;
                }
                LoadIds(KitGiven, stored.Granted);
                Puts($"Loaded {KitGiven.Count} starter kit grant(s) for this wipe.");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the starter kit list: {ex.Message}");
            }
        }

        void SaveKitGranted()
        {
            try { Interface.Oxide.DataFileSystem.WriteObject(KitDataFile, new KitGrantedFile { WipeId = wipeId, Granted = IdStrings(KitGiven) }); }
            catch (Exception ex) { PrintWarning($"Could not save the starter kit list: {ex.Message}"); }
        }

        // 2s later or rust overwrites the loadout
        void ScheduleStarterKit(BasePlayer player)
        {
            if (player == null || kitCfg == null || !kitCfg.Enabled) return;
            if (KitGiven.Contains(player.userID) || !KitPending.Add(player.userID)) return;

            var pid = player.userID;
            timer.Once(2.0f, () =>
            {
                KitPending.Remove(pid);
                var p = BasePlayer.FindByID(pid);
                if (p != null && p.IsConnected && !p.IsDead() && !p.IsSleeping()) TryGrantStarterKit(p);
            });
        }

        void GrantKitToOnline()
        {
            if (kitCfg == null || !kitCfg.Enabled) return;
            foreach (var p in BasePlayer.activePlayerList)
                if (p != null) TryGrantStarterKit(p);
        }

        void TryGrantStarterKit(BasePlayer player)
        {
            if (player == null || kitCfg == null || !kitCfg.Enabled) return;
            if (KitGiven.Contains(player.userID)) return;
            if (kitCfg.Items == null || kitCfg.Items.Count == 0) return;
            if (!player.IsConnected || player.IsDead() || player.IsSleeping()) return;

            int given = 0;
            foreach (var ki in kitCfg.Items)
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

                if (!item.MoveToContainer(player.inventory.containerMain) && !item.MoveToContainer(player.inventory.containerBelt))
                    item.Drop(player.GetDropPosition(), player.GetDropVelocity());
                given++;
            }

            // mark anyway
            KitGiven.Add(player.userID);
            SaveKitGranted();

            if (given > 0)
                player.ChatMessage("<color=#a78bfa>[SurvivalAdmins]</color> You have received your <color=#4ade80>Starter-Kit</color>. Good luck!");
        }
        #endregion

        #region Commands from the dashboard
        bool pollBusy;

        string lastPoll;
        bool lastPollHadCmds;

        // already ran commands, so a lost confirm doesn't run them twice
        struct DoneCommand
        {
            public DateTime At;
            public bool Failed;
        }

        readonly Dictionary<string, DoneCommand> DoneCmds = new Dictionary<string, DoneCommand>();

        enum CmdResult { Done, Failed, Waiting }

        // id, attempts
        readonly Dictionary<string, int> FailedCmds = new Dictionary<string, int>();
        const int MaxCommandAttempts = 3;

        void PollPendingCommands()
        {
            if (pollBusy) return;
            pollBusy = true;
            Send(RequestMethod.GET, "/pending-commands", "", 5f, (code, response) =>
            {
                pollBusy = false;
                if (code < 200 || code >= 300)
                {
                    if (code != 0) PrintWarning($"Command poll failed: HTTP {code}");
                    return;
                }
                if (string.IsNullOrEmpty(response)) return;

                // same body, nothing to do
                if (!lastPollHadCmds && response == lastPoll)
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
                lastPoll = response;
                lastPollHadCmds = data?.Commands != null && data.Commands.Count > 0;
                if (data == null) return;

                welcomeCfg = data.Welcome;
                gateCfg = data.DiscordGate;
                CheckForPluginUpdate(data.LatestPluginVersion);
                SetAnticheat(data.Anticheat && config.Categories.Anticheat);
                SetOriginItems(config.Categories.Loot ? data.OriginItems : null);
                kitCfg = data.StarterKit;
                GrantKitToOnline();

                if (lastPollHadCmds) RunCommands(data.Commands);
            });
        }

        void RunCommands(List<PendingCommand> commands)
        {
            var done = new List<string>();
            var failed = new List<string>();
            foreach (var cmd in commands)
            {
                if (cmd == null) continue;
                DoneCommand before;
                if (cmd.Id != null && DoneCmds.TryGetValue(cmd.Id, out before))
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
                    int attempts;
                    FailedCmds.TryGetValue(cmd.Id ?? "", out attempts);
                    attempts++;
                    bool givenUp = attempts >= MaxCommandAttempts;
                    if (givenUp) FailedCmds.Remove(cmd.Id ?? "");
                    else FailedCmds[cmd.Id ?? ""] = attempts;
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

        void ConfirmCommands(List<string> ids, string label, bool failed = false)
        {
            if (ids.Count == 0) return;
            var now = DateTime.UtcNow;
            foreach (var id in ids)
            {
                if (id == null) continue;
                DoneCmds[id] = new DoneCommand { At = now, Failed = failed };
                FailedCmds.Remove(id);
            }
            if (DoneCmds.Count > 200)
            {
                var cutoff = now.AddMinutes(-15);
                foreach (var k in DoneCmds.Where(kv => kv.Value.At < cutoff).Select(kv => kv.Key).ToList())
                    DoneCmds.Remove(k);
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

        CmdResult ExecuteCommand(PendingCommand cmd)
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
                    SkipBanReport.Add(target);
                    try
                    {
                        // -1 = permanent
                        long expiry = cmd.Duration > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + cmd.Duration : -1L;
                        ServerUsers.Set(target, ServerUsers.UserGroup.Banned, cmd.TargetName ?? "", reason, expiry);
                        ServerUsers.Save();
                    }
                    finally
                    {
                        SkipBanReport.Remove(target);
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
                    // offline - next poll
                    if (online == null) return CmdResult.Waiting;
                    string shown;
                    if (HardWarns.TryGetValue(online.userID, out shown) && shown == cmd.Id) return CmdResult.Waiting;
                    ShowHardWarnModal(online, reason ?? "Warning", cmd.Id);
                    return CmdResult.Waiting;

                case "chat_mute":
                    if (!hasTarget) return Invalid(cmd);
                    MuteList[target] = new MuteEntry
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
                    bool wasMuted = MuteList.Remove(target);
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
                    if (WelcomeOpen.Contains(online.userID) && WelcomeTests.TryGetValue(online.userID, out testId) && testId == cmd.Id)
                        return CmdResult.Waiting;
                    ShowWelcomeScreen(online, welcomeCfg ?? new WelcomeConfig
                    {
                        Enabled = true,
                        Title = "Welcome to the server",
                        Body = "Welcome! This is a test of the welcome screen.",
                        ButtonLabel = "OK"
                    }, cmd.Id);
                    return CmdResult.Waiting;

                default:
                    PrintWarning($"Unknown command type {cmd.Command} ({cmd.Id}), not run");
                    return CmdResult.Failed;
            }
        }

        CmdResult Invalid(PendingCommand cmd)
        {
            PrintWarning($"{cmd.Command}: invalid steam id {cmd.Target}");
            return CmdResult.Failed;
        }

        void RemoveServerUser(ulong steamId)
        {
            SkipUnbanReport.Add(steamId);
            try
            {
                ServerUsers.Remove(steamId);
                ServerUsers.Save();
            }
            finally
            {
                SkipUnbanReport.Remove(steamId);
            }
        }

        // remove expired time bans
        void SweepExpiredBans()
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

        // ban would get lost
        void GrantRole(ulong steamId, bool owner, string fallbackName)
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

        void RemoveRole(ulong steamId)
        {
            var entry = ServerUsers.Get(steamId);
            if (entry == null || (entry.group != ServerUsers.UserGroup.Owner && entry.group != ServerUsers.UserGroup.Moderator))
            {
                Puts($"remove_admin: {steamId} is not an owner or moderator, skipped");
                return;
            }

            string oldRole = entry.group == ServerUsers.UserGroup.Owner ? "owner" : "moderator";
            RemoveServerUser(steamId);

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
        // steam id, mute
        readonly Dictionary<ulong, MuteEntry> MuteList = new Dictionary<ulong, MuteEntry>();
        const string MuteDataFile = "SurvivalAdminsMutes";

        bool IsChatMuted(ulong steamId)
        {
            MuteEntry m;
            return MuteList.TryGetValue(steamId, out m) && !(m.ExpiresAtUtc.HasValue && m.ExpiresAtUtc.Value <= DateTime.UtcNow);
        }

        static string FormatMuteRemaining(MuteEntry m)
        {
            if (m == null || !m.ExpiresAtUtc.HasValue) return "permanently";
            var diff = m.ExpiresAtUtc.Value - DateTime.UtcNow;
            if (diff.TotalSeconds <= 0) return "expired";
            if (diff.TotalMinutes < 60) return $"for {Math.Max(1, (int)diff.TotalMinutes)} more min";
            if (diff.TotalHours < 24) return $"for {(int)diff.TotalHours}h {diff.Minutes}m more";
            return $"for {(int)diff.TotalDays}d {diff.Hours}h more";
        }

        void SendMuteNotice(BasePlayer player, string context)
        {
            if (player == null || !player.IsConnected) return;
            MuteEntry m;
            if (!MuteList.TryGetValue(player.userID, out m) || m == null) return;

            string reason = string.IsNullOrEmpty(m.Reason) ? "no reason given" : m.Reason;
            string remaining = FormatMuteRemaining(m);

            if (context == "connect")
            {
                player.ChatMessage("<color=#a78bfa>[SurvivalAdmins]</color> You are currently <color=#f87171>muted in global chat</color>.");
                player.ChatMessage($"<color=#a78bfa>Reason:</color> {reason}");
                player.ChatMessage($"<color=#a78bfa>Duration:</color> muted {remaining}. You will not see messages from other players until you are unmuted.");
            }
            else if (context == "send_blocked")
                player.ChatMessage($"<color=#a78bfa>[SurvivalAdmins]</color> You are muted ({remaining}). Reason: <color=#fbbf24>{reason}</color>");
            else
                player.ChatMessage($"<color=#a78bfa>[SurvivalAdmins]</color> You have been muted: <color=#fbbf24>{reason}</color> ({remaining}).");
        }

        static void SendUnmuteNotice(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            player.ChatMessage("<color=#4ade80>[SurvivalAdmins]</color> Your chat mute has been <color=#4ade80>lifted</color>. You can chat again.");
        }

        void LoadMutes()
        {
            try
            {
                var stored = Interface.Oxide.DataFileSystem.ReadObject<MutesFile>(MuteDataFile);
                MuteList.Clear();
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
                    MuteList[sid] = kv.Value;
                }
                Puts($"Loaded {MuteList.Count} active chat mute(s), {expired} expired and dropped");
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not load the mutes: {ex.Message}");
            }
        }

        void SaveMutes()
        {
            try
            {
                var file = new MutesFile();
                foreach (var kv in MuteList) file.Mutes[kv.Key.ToString()] = kv.Value;
                Interface.Oxide.DataFileSystem.WriteObject(MuteDataFile, file);
            }
            catch (Exception ex)
            {
                PrintWarning($"Could not save the mutes: {ex.Message}");
            }
        }

        void CleanupExpiredMutes()
        {
            if (MuteList.Count == 0) return;
            var now = DateTime.UtcNow;
            var expired = MuteList.Where(kv => kv.Value?.ExpiresAtUtc != null && kv.Value.ExpiresAtUtc.Value <= now)
                .Select(kv => kv.Key).ToList();
            if (expired.Count == 0) return;
            foreach (var sid in expired)
            {
                MuteList.Remove(sid);
                SendUnmuteNotice(BasePlayer.FindByID(sid));
                Puts($"Chat mute expired for {sid}");
            }
            SaveMutes();
        }
        #endregion
    }
}
