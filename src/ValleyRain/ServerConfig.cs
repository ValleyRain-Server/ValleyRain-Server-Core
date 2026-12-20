#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace ValleyRain
{
    /// <summary>
    /// Layered, file-backed configuration for the headless dedicated server.
    /// Values are read from <c>config.json</c> beside the executable by <see cref="ConfigLoader"/>.
    /// </summary>
    public sealed class ServerConfig
    {
        private static volatile ServerConfig _current = new ServerConfig();

        [ThreadStatic]
        private static ServerConfig? _scopedCurrent;

        /// <summary>
        /// Active configuration. Offline panel requests push a thread-local override so
        /// different instances can be served concurrently without clobbering each other.
        /// </summary>
        public static ServerConfig Current
        {
            get => _scopedCurrent ?? _current;
            internal set
            {
                if (_scopedCurrent != null)
                    _scopedCurrent = value;
                else
                    _current = value;
            }
        }

        internal static ServerConfig? PushScope(ServerConfig config)
        {
            ServerConfig? previous = _scopedCurrent;
            _scopedCurrent = config;
            return previous;
        }

        internal static void PopScope(ServerConfig? previous) => _scopedCurrent = previous;

        public NetworkSection Network { get; set; } = new NetworkSection();
        public WorldSection World { get; set; } = new WorldSection();
        public SimulationSection Simulation { get; set; } = new SimulationSection();
        public PathsSection Paths { get; set; } = new PathsSection();
        public LoggingSection Logging { get; set; } = new LoggingSection();
        public HostSection Host { get; set; } = new HostSection();
        public PluginSection Plugins { get; set; } = new PluginSection();
        public SmapiSection Smapi { get; set; } = new SmapiSection();
        public ModMarketSection ModMarket { get; set; } = new ModMarketSection();
        public ConsoleSection Console { get; set; } = new ConsoleSection();
        public BackupSection Backup { get; set; } = new BackupSection();
        public AccessSection Access { get; set; } = new AccessSection();
        public RemoteSection Remote { get; set; } = new RemoteSection();
        public DiagnosticsSection Diagnostics { get; set; } = new DiagnosticsSection();
        public MaintenanceSection Maintenance { get; set; } = new MaintenanceSection();
        public UpdateSection Update { get; set; } = new UpdateSection();
        public FrpSection Frp { get; set; } = new FrpSection();

        /// <summary>Automatic world backups (zip snapshots under the saves directory).</summary>
        public sealed class BackupSection
        {
            /// <summary>Enables scheduled/save-triggered backups.</summary>
            public bool Enabled { get; set; } = false;

            /// <summary>Back up once before the world starts loading.</summary>
            public bool OnStartup { get; set; } = true;

            /// <summary>Minutes between automatic backups; 0 disables the timer.</summary>
            public int IntervalMinutes { get; set; } = 0;

            /// <summary>Back up right after the overnight save that starts a new in-game day.</summary>
            public bool AutoOnOvernight { get; set; } = true;

            /// <summary>Back up right after the save performed during a graceful shutdown.</summary>
            public bool AutoOnShutdown { get; set; } = true;

            /// <summary>How many snapshots to keep per world; older ones are deleted.</summary>
            public int Keep { get; set; } = 7;

            /// <summary>Destination folder; relative paths are resolved against the saves directory.</summary>
            public string Directory { get; set; } = "backups";
        }

        /// <summary>Whitelist and AFK behaviour.</summary>
        public sealed class AccessSection
        {
            /// <summary>When true, only whitelisted farmhands may join.</summary>
            public bool WhitelistEnabled { get; set; } = false;

            /// <summary>Whitelisted unique multiplayer ids or farmer names.</summary>
            public List<string> Whitelist { get; set; } = new();

            /// <summary>Kick players with no movement/chat/command for this many minutes; 0 disables AFK checks.</summary>
            public int AfkTimeoutMinutes { get; set; } = 0;

            public string AfkKickMessage { get; set; } = "你已挂机太久，已被服务器移出。";
        }

        /// <summary>Optional local HTTP endpoint for health, metrics and remote commands.</summary>
        public sealed class RemoteSection
        {
            public bool Enabled { get; set; } = false;
            public string BindAddress { get; set; } = "127.0.0.1";
            public int Port { get; set; } = 24643;

            /// <summary>Required as <c>X-Auth-Token</c> for the command endpoint; empty disables commands.</summary>
            public string Token { get; set; } = "";
        }

        /// <summary>Runtime diagnostics that are useful before a mod/content deployment.</summary>
        public sealed class DiagnosticsSection
        {
            /// <summary>Log a warning when one simulation tick takes longer than this; 0 disables.</summary>
            public int SlowTickMs { get; set; } = 50;

            /// <summary>Log a slow-tick summary every N seconds; 0 disables the summary.</summary>
            public int SummarySeconds { get; set; } = 60;

            /// <summary>
            /// Per-tick time budget in milliseconds. Sustained overruns trigger lightweight load
            /// shedding (longer snapshot/TUI cadence, alternating idle-location updates). 0 disables.
            /// </summary>
            public int TickBudgetMs { get; set; } = 12;

            /// <summary>Allow automatic load shedding when the tick budget is exceeded.</summary>
            public bool DegradeUnderLoad { get; set; } = true;

            /// <summary>
            /// Log a warning when a single plugin callback (event listener or command) takes longer
            /// than this many milliseconds; 0 disables the check.
            /// </summary>
            public int PluginHandlerWarnMs { get; set; } = 500;

            /// <summary>
            /// Automatically disable a plugin event listener after this many consecutive slow calls;
            /// 0 disables the circuit breaker. Disabled listeners are logged as alerts.
            /// </summary>
            public int PluginHandlerTripCount { get; set; } = 10;
        }

        /// <summary>Optional daily maintenance restart with in-game countdown announcements.</summary>
        public sealed class MaintenanceSection
        {
            /// <summary>Enable the daily restart. Without a watchdog the server stays stopped.</summary>
            public bool Enabled { get; set; } = false;

            /// <summary>Local time of day as <c>HHmm</c> or <c>HH:mm</c>, e.g. <c>0400</c>.</summary>
            public string DailyRestartTime { get; set; } = "0400";

            /// <summary>Minutes before the restart to start warning players; 0 disables warnings.</summary>
            public int WarnMinutes { get; set; } = 10;
        }

        /// <summary>Notify-only update check (no automatic download/replace).</summary>
        public sealed class UpdateSection
        {
            public bool Enabled { get; set; } = false;

            /// <summary>GitHub/Gitee repository as <c>owner/repo</c>.</summary>
            public string Repository { get; set; } = "";

            /// <summary>auto, github or gitee.</summary>
            public string Source { get; set; } = "auto";

            public bool CheckOnStartup { get; set; } = true;
        }

        /// <summary>
        /// Sakura FRP integration. Sakura FRP is a hosted frp service; the panel API is not public,
        /// so ValleyRain does not create tunnels. Instead it manages a local <c>frpc</c> process
        /// with a config downloaded from the panel, generates a template that matches the real
        /// UDP listen port, and detects when every peer arrives via loopback (i.e. behind FRP).
        /// </summary>
        public sealed class FrpSection
        {
            /// <summary>Enables the frpc process manager and related commands.</summary>
            public bool Enabled { get; set; } = false;

            /// <summary>Path to <c>frpc.exe</c>; relative paths resolve beside the server executable.</summary>
            public string ExecutablePath { get; set; } = "";

            /// <summary>frpc config file (TOML or INI); relative paths resolve beside the executable.</summary>
            public string ConfigPath { get; set; } = "frp/frpc.toml";

            /// <summary>Start frpc together with the server.</summary>
            public bool AutoStart { get; set; } = false;

            /// <summary>Restart frpc automatically if it exits unexpectedly.</summary>
            public bool RestartOnExit { get; set; } = true;

            /// <summary>Delay before an automatic restart.</summary>
            public int RestartDelaySeconds { get; set; } = 5;

            /// <summary>Local address frpc should forward to. Behind the tunnel the server sees loopback.</summary>
            public string LocalAddress { get; set; } = "127.0.0.1";

            /// <summary>Local port frpc should forward to; 0 uses <see cref="NetworkSection.Port"/>.</summary>
            public int LocalPort { get; set; } = 0;

            /// <summary>Tunnel type; Stardew Valley uses <c>udp</c>.</summary>
            public string TunnelType { get; set; } = "udp";

            /// <summary>Remote port shown by the Sakura panel; 0 leaves a placeholder in the template.</summary>
            public int RemotePort { get; set; } = 0;

            /// <summary>Node host from the Sakura panel (used only for the template).</summary>
            public string NodeHost { get; set; } = "";

            /// <summary>Node frps port from the Sakura panel (used only for the template).</summary>
            public int NodePort { get; set; } = 7000;

            /// <summary>Node auth token from the Sakura panel (written into the generated template).</summary>
            public string Token { get; set; } = "";

            /// <summary>
            /// Sakura FRP access key. When set together with <see cref="SakuraTunnelId"/>, frpc runs
            /// in Sakura direct mode (<c>-f key:tunnel -n</c>) and pulls its config from the panel.
            /// </summary>
            public string SakuraAccessKey { get; set; } = "";

            /// <summary>Sakura FRP tunnel id used by the direct mode.</summary>
            public int SakuraTunnelId { get; set; } = 0;

            /// <summary>Optional note written into the template; access auth is configured in the panel.</summary>
            public bool DetectLoopback { get; set; } = true;
        }

        /// <summary>Operator console / dashboard behaviour.</summary>
        public sealed class ConsoleSection
        {
            /// <summary>
            /// Full-screen dashboard on startup when standard input and output are a real
            /// terminal. Set to false (or pass <c>--no-tui</c>) for plain scrolling logs.
            /// </summary>
            public bool Tui { get; set; } = true;
        }

        public sealed class LoggingSection
        {
            /// <summary>
            /// Lowest severity written to the console: Trace, Debug, Info, Warn, Error, Fatal or Off.
            /// <c>--log-level</c>, <c>--verbose</c>, <c>--quiet</c> and <c>VALLEY_LOG_LEVEL</c> take precedence.
            /// </summary>
            public string MinimumLevel { get; set; } = "Info";

            /// <summary>Write every accepted entry to <c>&lt;Directory&gt;/server-YYYYMMDD.log</c>.</summary>
            public bool File { get; set; } = true;

            /// <summary>Log directory; relative paths resolve beside the server executable.</summary>
            public string Directory { get; set; } = "logs";

            /// <summary>Delete daily log files older than this many days.</summary>
            public int KeepDays { get; set; } = 7;

            /// <summary>Record mutating dashboard requests in <c>logs/audit-YYYYMMDD.log</c>.</summary>
            public bool Audit { get; set; } = true;
        }

        public sealed class NetworkSection
        {
            public int Port { get; set; } = 24642;
            public int MaxConnections { get; set; } = 16;
            public float ConnectionTimeoutSeconds { get; set; } = 30f;
            public float PingIntervalSeconds { get; set; } = 5f;
            public int MaximumTransmissionUnit { get; set; } = 1200;

            /// <summary>Warn when combined sent+received traffic exceeds this many KB/s; 0 disables.</summary>
            public int BandwidthWarnKBps { get; set; } = 0;
        }

        public sealed class WorldSection
        {
            public int FarmType { get; set; } = 0;
            public string FarmName { get; set; } = "HeadlessFarm";
            public string HostName { get; set; } = "Host";
            public ulong Seed { get; set; } = 0;
            public int StartingCabins { get; set; } = 4;
            public bool CabinsSeparate { get; set; } = false;
            public int MaxFarmhands { get; set; } = 4;
            public int StarterParsnipSeeds { get; set; } = 15;

            /// <summary>
            /// Community Center bundle set for newly created worlds: <c>Default</c> or <c>Remixed</c>.
            /// Ignored when an existing save is loaded.
            /// </summary>
            public string BundleType { get; set; } = "Default";

            /// <summary>
            /// Whether farmhands may move/paint buildings: <c>On</c>, <c>OwnedBuildings</c> or <c>Off</c>.
            /// Applied to <c>FarmerTeam.farmhandsCanMoveBuildings</c> at startup and persisted in the save.
            /// </summary>
            public string BuildingPermission { get; set; } = "On";
        }

        public sealed class SimulationSection
        {
            public int MillisecondsPerTenMinutes { get; set; } = 7000;

            /// <summary>
            /// Grace period (ms) after 02:00 before the server force-passes-out farmhands who never
            /// went to bed, so an AFK menu cannot block the overnight rollover.
            /// </summary>
            public int PassoutGraceMilliseconds { get; set; } = 10000;

            /// <summary>
            /// After a forced passout, how long (ms) an unresponsive client may keep the server waiting
            /// before it is disconnected; 0 disables the disconnect fallback.
            /// </summary>
            public int PassoutKickTimeoutMilliseconds { get; set; } = 15000;

            /// <summary>
            /// Seconds a lobby connection may stay connected without finishing PlayerIntroduction
            /// before the server closes it; 0 disables the check.
            /// </summary>
            public int JoinTimeoutSeconds { get; set; } = 120;

            /// <summary>
            /// Seconds an authenticated player may send no packets at all before the server
            /// disconnects them; 0 disables the check.
            /// </summary>
            public int PeerSilenceTimeoutSeconds { get; set; } = 120;

            /// <summary>
            /// Milliseconds of silence after which a reconnecting client may take over a farmhand
            /// slot that a crashed session still holds; 0 disables the takeover.
            /// </summary>
            public int StaleSessionReclaimMilliseconds { get; set; } = 15000;

            /// <summary>
            /// When true, the <c>save</c> command returns after staging the snapshot in memory and
            /// lets the ordered background committer finalize the files. Shutdown always waits.
            /// </summary>
            public bool AsyncSave { get; set; } = false;

            /// <summary>
            /// Save automatically every N minutes while players are online. The snapshot is staged
            /// on the simulation thread and committed in the background. 0 disables autosave.
            /// </summary>
            public int AutosaveMinutes { get; set; } = 0;
        }

        /// <summary>
        /// Behaviour of the virtual host farmer (the "bot owner") that stands in for
        /// an absent player and votes on overnight transitions.
        /// </summary>
        public sealed class HostSection
        {
            /// <summary>
            /// <c>players</c>: the host only adds its vote once every online farmhand is in bed.
            /// <c>always</c>: at <see cref="SleepTime"/> the host puts everyone to bed and ends the day.
            /// <c>off</c>: the host never votes; sleeping requires every player plus the host.
            /// </summary>
            public string AutoSleep { get; set; } = "players";

            /// <summary>In-game time (HHMM, 600-2600) used by <c>AutoSleep: always</c>.</summary>
            public int SleepTime { get; set; } = 2400;

            /// <summary>Sent privately to a player right after they join. Supports {player} {farm} {online} {max}.</summary>
            public string WelcomeMessage { get; set; } = "欢迎 {player} 来到 {farm}！";

            /// <summary>Message of the day; empty disables it. Sent on join and by <c>/motd</c>.</summary>
            public string Motd { get; set; } = "";

            /// <summary>Broadcast "X joined / left" chat lines.</summary>
            public bool AnnounceJoinLeave { get; set; } = true;
        }

        public sealed class PluginSection
        {
            /// <summary>Set to false to ignore everything under the plugins directory.</summary>
            public bool Enabled { get; set; } = true;

            /// <summary>
            /// When true, plugins without an explicit <c>permissions</c> list are rejected
            /// instead of being granted every capability in compatibility mode.
            /// </summary>
            public bool RequireExplicitPermissions { get; set; } = false;

            /// <summary>Watch <c>plugins/*.vsp</c> and hot-reload changed packages automatically.</summary>
            public bool AutoReload { get; set; } = false;

            /// <summary>
            /// Load plugin packages from folders (<c>plugins/&lt;名字&gt;/plugin.json + *.dll</c>)
            /// instead of forcing a <c>.vsp</c> pack, and watch those folders for rebuilds.
            /// Intended for plugin development only.
            /// </summary>
            public bool DevelopmentMode { get; set; } = false;

            /// <summary>
            /// Reload packages that depend on a changed package as well, so a shared API
            /// contract never keeps an outdated copy of its dependency.
            /// </summary>
            public bool CascadeReload { get; set; } = true;

            /// <summary>
            /// Automatically unload a plugin after <see cref="ErrorThreshold"/> errors inside
            /// <see cref="ErrorWindowSeconds"/>. The plugin stays enabled in config.json and is
            /// retried on the next server start.
            /// </summary>
            public bool AutoDisableOnError { get; set; } = true;

            /// <summary>Sliding window for the error circuit breaker, in seconds.</summary>
            public int ErrorWindowSeconds { get; set; } = 60;

            /// <summary>Errors inside the window before a plugin is auto-disabled; 0 disables the breaker.</summary>
            public int ErrorThreshold { get; set; } = 20;

            /// <summary>Reject plugins whose package SHA-256 is not in the trusted list.</summary>
            public bool RequireTrustedPackage { get; set; } = false;

            /// <summary>When true every .vsp must ship a valid <c>&lt;包&gt;.vsp.sig</c>.</summary>
            public bool RequireSignedPackages { get; set; } = false;

            /// <summary>Public RSA key (XML) used to verify package signatures; relative to the server directory.</summary>
            public string SigningPublicKey { get; set; } = "";

            /// <summary>Trusted .vsp SHA-256 values (dashes/colons are ignored, case-insensitive).</summary>
            public List<string> TrustedSha256 { get; set; } = new();

            /// <summary>Maximum plugin API commands per minute per plugin; 0 disables the limit.</summary>
            public int CommandsPerMinute { get; set; } = 0;

            /// <summary>Maximum plugin chat lines per minute per plugin; 0 disables the limit.</summary>
            public int ChatsPerMinute { get; set; } = 0;

            /// <summary>
            /// Collect per-plugin activity timings for <c>plugins profile</c>. Recording is a
            /// dictionary lookup per event/command/task, so it can stay on outside benchmarks.
            /// </summary>
            public bool Profiling { get; set; } = true;

            /// <summary>Activity slower than this (ms) counts as a slow call and keeps a stack sample.</summary>
            public int SlowOperationMs { get; set; } = 50;

            /// <summary>
            /// Warn when the same activity accumulates slow calls faster than <see cref="SlowAlertCount"/>
            /// per <see cref="SlowAlertWindowSeconds"/>. Requires <see cref="Profiling"/>.
            /// </summary>
            public bool SlowAlertEnabled { get; set; } = true;

            /// <summary>Slow calls inside the window before one alert is logged; 0 falls back to 5.</summary>
            public int SlowAlertCount { get; set; } = 5;

            /// <summary>Sliding window (seconds) for the slow-call alert; the window doubles as cooldown.</summary>
            public int SlowAlertWindowSeconds { get; set; } = 60;

            /// <summary>
            /// Enable per-plugin CPU/allocation soft quotas. Activities are summed per window and
            /// compared against <see cref="CpuQuotaMsPerSecond"/> and
            /// <see cref="AllocationQuotaMbPerMinute"/>; breaching only logs a warning unless
            /// <see cref="QuotaAutoDisable"/> is on.
            /// </summary>
            public bool ResourceQuotaEnabled { get; set; } = false;

            /// <summary>Average plugin activity milliseconds per wall-clock second; 0 disables the CPU quota.</summary>
            public int CpuQuotaMsPerSecond { get; set; } = 400;

            /// <summary>Allocated megabytes per minute inside plugin callbacks; 0 disables the memory quota.</summary>
            public int AllocationQuotaMbPerMinute { get; set; } = 256;

            /// <summary>Quota settlement window in seconds.</summary>
            public int QuotaWindowSeconds { get; set; } = 60;

            /// <summary>Consecutive over-quota windows before the optional fuse trips.</summary>
            public int QuotaConsecutiveWindows { get; set; } = 3;

            /// <summary>Unload a plugin after <see cref="QuotaConsecutiveWindows"/> over-quota windows.</summary>
            public bool QuotaAutoDisable { get; set; } = false;

            /// <summary>Plugin root folder; relative paths resolve beside the executable.</summary>
            public string Directory { get; set; } = "plugins";

            /// <summary>
            /// Folder names under <see cref="Directory"/> that must not be loaded.
            /// A <c>.disabled</c> marker file inside a plugin folder has the same effect.
            /// </summary>
            public List<string> Disabled { get; set; } = new();

            public bool IsDisabled(string folderName)
            {
                if (string.IsNullOrWhiteSpace(folderName))
                    return false;

                return Disabled.Any(name => string.Equals(name?.Trim(), folderName, StringComparison.OrdinalIgnoreCase));
            }

            public string ResolvePluginsRoot()
            {
                string dir = string.IsNullOrWhiteSpace(Directory) ? "plugins" : Directory.Trim();
                return InstanceContext.Resolve(dir);
            }
        }

        /// <summary>
        /// SMAPI mod support. The server loads standard <c>mods/&lt;Mod&gt;/manifest.json</c>
        /// mods in-process; the network protocol stays unchanged, so vanilla clients can join.
        /// </summary>
        public sealed class SmapiSection
        {
            /// <summary>Set to false to skip SMAPI entirely and run the plain server.</summary>
            public bool Enabled { get; set; } = true;

            /// <summary>SMAPI mod root folder; relative paths resolve beside the executable.</summary>
            public string Directory { get; set; } = "mods";

            /// <summary>Log mod network traffic (reserved for the P2 mod-message bridge).</summary>
            public bool LogNetworkTraffic { get; set; } = false;

            /// <summary>Enable SMAPI's paranoid warnings for mods that may not be server-safe.</summary>
            public bool ParanoidWarnings { get; set; } = false;

            /// <summary>
            /// Install SMAPI's content pipeline so <c>AssetRequested</c>/<c>AssetReady</c> work and
            /// data-editing mods (e.g. ContentPatcher) apply before the world is created.
            /// </summary>
            public bool ContentPipeline { get; set; } = true;

            public string ResolveModsRoot()
            {
                string dir = string.IsNullOrWhiteSpace(Directory) ? "mods" : Directory.Trim();
                return InstanceContext.Resolve(dir);
            }
        }

        /// <summary>
        /// SMAPI mod market: search and install mods from NexusMods / CurseForge, check updates
        /// on a timer and keep one-click updates. API keys are optional; sources without a key
        /// are simply hidden.
        /// </summary>
        public sealed class ModMarketSection
        {
            /// <summary>Enables the market endpoints and commands.</summary>
            public bool Enabled { get; set; } = true;

            /// <summary>NexusMods personal API key (free accounts can read metadata only).</summary>
            public string NexusApiKey { get; set; } = "";

            /// <summary>CurseForge for Studios API key.</summary>
            public string CurseForgeApiKey { get; set; } = "";

            /// <summary>Check installed mods for updates every N hours; 0 disables the timer.</summary>
            public int UpdateCheckHours { get; set; } = 6;

            /// <summary>Maximum download size for one mod archive.</summary>
            public int MaxDownloadMB { get; set; } = 200;

            /// <summary>Folder (relative to the mods root) receiving replaced/removed mod folders.</summary>
            public string TrashDirectory { get; set; } = ".trash";

            /// <summary>
            /// Where the Forge catalogue comes from: <c>github</c>, <c>gitee</c> (prebuilt catalog.json,
            /// no API key needed) or <c>official</c> (sync straight from the CurseForge API with a key).
            /// </summary>
            public string CatalogSource { get; set; } = "github";

            /// <summary>Raw URL of <c>catalog.json</c> hosted on GitHub (default: the ValleyRain-Mod-Market repository).</summary>
            public string CatalogGithubUrl { get; set; } =
                "https://raw.githubusercontent.com/ValleyRain-Server/ValleyRain-Mod-Market/main/catalog.json";

            /// <summary>Raw URL of <c>catalog.json</c> hosted on Gitee (optional mirror).</summary>
            public string CatalogGiteeUrl { get; set; } = "";

            /// <summary>
            /// Raw URL of <c>nexus-catalog.json</c> hosted on GitHub. Built from the SMAPI
            /// compatibility list so Nexus mods can be browsed without an API key.
            /// </summary>
            public string NexusCatalogGithubUrl { get; set; } =
                "https://raw.githubusercontent.com/ValleyRain-Server/ValleyRain-Mod-Market/main/nexus-catalog.json";

            /// <summary>Raw URL of <c>nexus-catalog.json</c> hosted on Gitee (optional mirror).</summary>
            public string NexusCatalogGiteeUrl { get; set; } = "";
        }

        public sealed class PathsSection
        {
            /// <summary>
            /// Directory holding the game Content assets. Empty auto-detects;
            /// <c>VALLEY_CONTENT_PATH</c> takes precedence.
            /// </summary>
            public string ContentPath { get; set; } = "";

            /// <summary>
            /// Directory holding native Stardew Valley save folders (<c>&lt;FarmName&gt;_&lt;GameId&gt;</c>).
            /// Relative paths resolve beside the server executable. Overridable via <c>VALLEY_SAVES_PATH</c>.
            /// </summary>
            public string SavesDirectory { get; set; } = "saves";

            /// <summary>
            /// Legacy property alias kept so existing <c>config.json</c> files deserialize cleanly.
            /// </summary>
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? SaveDirectory { get; set; }

            /// <summary>
            /// Save folder name under <see cref="SavesDirectory"/> to load on startup,
            /// <c>new</c> for a fresh world, or empty for the newest save.
            /// </summary>
            public string WorldSave { get; set; } = "";

            /// <summary>
            /// One-shot world selection applied on the next start, then cleared. Lets the WebUI
            /// queue a world switch while the server is running (a running save would otherwise
            /// overwrite <see cref="WorldSave"/>). Empty means no pending selection.
            /// </summary>
            public string NextWorldSave { get; set; } = "";

            /// <summary>
            /// Whether to ask which world to load when running with an interactive console.
            /// </summary>
            public bool AskForWorldOnStartup { get; set; } = true;

            public string ResolveSavesRoot()
            {
                string dir = string.IsNullOrWhiteSpace(SavesDirectory) ? "saves" : SavesDirectory.Trim();
                if (Path.IsPathRooted(dir))
                {
                    // A config copied from another machine can point at a drive that does not
                    // exist here; fall back to the server folder instead of failing at startup.
                    string? root = Path.GetPathRoot(dir);
                    if (!string.IsNullOrEmpty(root) && !Directory.Exists(root))
                    {
                        Log.Warn("Paths", $"SavesDirectory 所在位置 {root} 不存在，已回退到服务端目录下的 saves。");
                        return InstanceContext.Resolve("saves");
                    }

                    return InstanceContext.Resolve(dir);
                }

                return InstanceContext.Resolve(dir);
            }
        }
    }
}
