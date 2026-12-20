#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ValleyRain.Cli.Tui;
using StardewValley;

namespace ValleyRain
{
    internal enum SettingKind
    {
        Text,
        Integer,
        Unsigned,
        Decimal,
        Toggle,
        Choice,
        ReadOnly
    }

    /// <summary>One editable entry of <c>config.json</c>.</summary>
    internal sealed class ServerSetting
    {
        public string Key { get; init; } = "";
        public string Group { get; init; } = "";
        public string Label { get; init; } = "";
        public SettingKind Kind { get; init; }

        /// <summary>True when the value is only read while the server starts.</summary>
        public bool NeedsRestart { get; init; }

        public double Minimum { get; init; } = double.MinValue;
        public double Maximum { get; init; } = double.MaxValue;

        /// <summary>Canonical values for <see cref="SettingKind.Choice"/>.</summary>
        public string[] Choices { get; init; } = Array.Empty<string>();

        /// <summary>False for values where an empty string is meaningful (MOTD, content path...).</summary>
        public bool Required { get; init; }

        public string Hint { get; init; } = "";

        public Func<string> Read { get; init; } = () => "";
        public Action<string> Write { get; init; } = _ => { };
    }

    /// <summary>Immutable view of one setting for the dashboard.</summary>
    internal sealed class SettingSnapshot
    {
        public string Key { get; init; } = "";
        public string Group { get; init; } = "";
        public string Label { get; init; } = "";
        public string Value { get; init; } = "";
        public bool NeedsRestart { get; init; }
        public bool Required { get; init; }
        public SettingKind Kind { get; init; }
        public string[] Choices { get; init; } = Array.Empty<string>();
        public string Hint { get; init; } = "";
    }

    /// <summary>
    /// Registry of the runtime-editable <c>config.json</c> keys.
    ///
    /// Every entry knows how to read and write <see cref="ServerConfig.Current"/> and whether the
    /// value takes effect immediately (the simulation reads it each tick) or only after a restart
    /// (transport, world identity, paths, plugin discovery). <see cref="Set"/> validates the input,
    /// applies the value, triggers the few side effects that are hot, and persists the file.
    /// </summary>
    internal static class ServerSettings
    {
        public const string GroupNetwork = "网络";
        public const string GroupWorld = "世界与主机";
        public const string GroupRuntime = "日志与模拟";
        public const string GroupSimulation = "游戏模拟";
        public const string GroupInterface = "界面与日志";
        public const string GroupPlugins = "插件配置";
        public const string GroupBackup = "备份";
        public const string GroupAccess = "访问控制";
        public const string GroupRemote = "远程控制";
        public const string GroupDiagnostics = "诊断";
        public const string GroupUpdate = "更新";
        public const string GroupMaintenance = "维护";
        public const string GroupFrp = "樱花FRP";

        private static readonly List<ServerSetting> settings = Build();

        [ThreadStatic]
        private static bool suppressSideEffects;

        /// <summary>Skips hot side effects when settings are edited by the panel's offline WebUI.</summary>
        internal static bool SuppressSideEffects
        {
            get => suppressSideEffects;
            set => suppressSideEffects = value;
        }

        public static IReadOnlyList<ServerSetting> All => settings;

        public static ServerSetting? Find(string key) =>
            settings.FirstOrDefault(setting => string.Equals(setting.Key, key, StringComparison.OrdinalIgnoreCase));

        public static string ReadValue(string key) => Find(key)?.Read() ?? "";

        public static List<SettingSnapshot> Snapshot() => settings.Select(setting => new SettingSnapshot
        {
            Key = setting.Key,
            Group = setting.Group,
            Label = setting.Label,
            Value = setting.Read(),
            NeedsRestart = setting.NeedsRestart,
            Required = setting.Required,
            Kind = setting.Kind,
            Choices = setting.Choices,
            Hint = setting.Hint
        }).ToList();

        /// <summary>
        /// Validates and applies one value. Returns an operator-facing error, or null on success.
        /// </summary>
        /// <param name="needsRestart">True when the new value only takes effect after a restart.</param>
        public static string? Set(string key, string raw, out bool needsRestart)
        {
            needsRestart = false;

            ServerSetting? setting = Find(key);
            if (setting == null)
                return $"未知设置项 '{key}'。输入 config 查看全部设置项。";

            string? error = Normalize(setting, raw, out string value);
            if (error != null)
                return error;

            string oldValue = setting.Read();
            setting.Write(value);

            // Only runtime edits are persisted; startup overrides stay runtime-only.
            ConfigLoader.MarkEdited(setting.Key);
            needsRestart = setting.NeedsRestart;

            if (!ConfigLoader.Save())
            {
                setting.Write(oldValue);
                return $"无法写入 config.json，{setting.Key} 未修改（详见日志）。";
            }

            if (SuppressSideEffects)
                return null;

            // Persist first, then apply runtime side effects so a save failure cannot leave
            // the running server and the file disagreeing.
            ApplySideEffects(setting, value);

            // Interface mode has asymmetric costs: dropping the dashboard is instant, starting
            // it requires the game loop to own the console again.
            if (setting.Key == "Console.Tui")
            {
                if (string.Equals(value, "CLI", StringComparison.OrdinalIgnoreCase))
                {
                    if (TuiApp.IsActive)
                        TuiApp.RequestExitToConsole();
                }
                else if (!TuiApp.IsActive)
                {
                    // The command reader owns the console right now: stop it, then let the
                    // simulation loop start the dashboard on its next tick.
                    ConsoleCommandReader.Stop();
                    ConsoleCommandReader.RequestTuiStart();
                    Log.Info("TUI", "正在切换到 TUI 模式…");
                }
            }

            return null;
        }

        /// <summary>Human readable list used by the <c>config</c> command.</summary>
        public static IEnumerable<string> DescribeAll()
        {
            static string Fit(string value, int width) =>
                value.Length <= width ? value : value[..(width - 1)] + "…";

            string? group = null;
            foreach (ServerSetting setting in settings)
            {
                if (setting.Group != group)
                {
                    group = setting.Group;
                    yield return $"[{group}]";
                }

                string restart = setting.NeedsRestart ? "（需重启）" : "";
                yield return $"  {setting.Key,-36} {Fit(setting.Read(), 24),-24}{restart}";
            }
        }

        // ---------------------------------------------------------------- validation

        private static bool IsValidBindAddress(string value)
        {
            if (value is "*" or "+" or "localhost")
                return true;
            return System.Net.IPAddress.TryParse(value.Trim('[', ']'), out _);
        }

        private static string? Normalize(ServerSetting setting, string raw, out string value)
        {
            value = (raw ?? "").Trim();

            switch (setting.Kind)
            {
                case SettingKind.Text:
                    if (setting.Required && value.Length == 0)
                        return $"{setting.Key} 不能为空。";
                    if (value.Length > 0 && IsPathKey(setting.Key) && !PathRootExists(value))
                        return $"{setting.Key} 所在的磁盘或位置不存在：{value}";
                    if (setting.Key == "Remote.BindAddress" && value.Length > 0 && !IsValidBindAddress(value))
                        return "Remote.BindAddress 只能是 IP 地址（如 127.0.0.1 / 0.0.0.0）或 *、+、localhost。";
                    return null;

                case SettingKind.Integer:
                {
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
                        return $"{setting.Key} 需要整数（当前输入 '{value}'）。";
                    if (number < setting.Minimum || number > setting.Maximum)
                        return $"{setting.Key} 必须在 {setting.Minimum:0} - {setting.Maximum:0} 之间。";
                    value = number.ToString(CultureInfo.InvariantCulture);
                    return null;
                }

                case SettingKind.Unsigned:
                {
                    if (!ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong number))
                        return $"{setting.Key} 需要非负整数（当前输入 '{value}'）。";
                    value = number.ToString(CultureInfo.InvariantCulture);
                    return null;
                }

                case SettingKind.Decimal:
                {
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) &&
                        !double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number))
                        return $"{setting.Key} 需要数字（当前输入 '{value}'）。";
                    if (double.IsNaN(number) || number < setting.Minimum || number > setting.Maximum)
                        return $"{setting.Key} 必须在 {setting.Minimum:0.###} - {setting.Maximum:0.###} 之间。";
                    value = number.ToString("0.###", CultureInfo.InvariantCulture);
                    return null;
                }

                case SettingKind.Toggle:
                {
                    switch (value.ToLowerInvariant())
                    {
                        case "true": case "on": case "yes": case "1": case "开": case "开启":
                            value = "true";
                            return null;
                        case "false": case "off": case "no": case "0": case "关": case "关闭":
                            value = "false";
                            return null;
                        default:
                            return $"{setting.Key} 需要 开/关（true/false）。";
                    }
                }

                case SettingKind.Choice:
                {
                    string input = value;
                    if (setting.Key == "Console.Tui")
                    {
                        switch (input.ToLowerInvariant())
                        {
                            case "true": case "on": case "1": case "开": input = "TUI"; break;
                            case "false": case "off": case "0": case "关": input = "CLI"; break;
                        }
                    }

                    string? match = setting.Choices.FirstOrDefault(choice =>
                        string.Equals(choice, input, StringComparison.OrdinalIgnoreCase));
                    if (match == null)
                        return $"{setting.Key} 只能是：{string.Join(" / ", setting.Choices)}。";
                    value = match;
                    return null;
                }

                case SettingKind.ReadOnly:
                    return $"{setting.Key} 是只读项：{setting.Hint}";
            }

            return null;
        }

        // ---------------------------------------------------------------- hot side effects

        private static bool IsPathKey(string key) => key is
            "Paths.ContentPath" or "Paths.SavesDirectory" or "Plugins.Directory";

        private static bool PathRootExists(string path)
        {
            try
            {
                string? root = Path.GetPathRoot(path);
                return string.IsNullOrEmpty(root) || Directory.Exists(root);
            }
            catch
            {
                return true;
            }
        }

        private static void ApplySideEffects(ServerSetting setting, string value)
        {
            switch (setting.Key)
            {
                case "Logging.MinimumLevel":
                    if (Log.TryParseLevel(value, out LogLevel level))
                        Log.MinimumLevel = level;
                    break;

                case "Logging.File":
                case "Logging.Directory":
                case "Logging.KeepDays":
                    Log.ConfigureFile(
                        ServerConfig.Current.Logging.File,
                        ServerConfig.Current.Logging.Directory,
                        ServerConfig.Current.Logging.KeepDays);
                    break;

                case "World.MaxFarmhands":
                    // Join checks re-read the setting, but the transport's slot count and the
                    // advertised world limit are snapshots taken at startup: grow them here so
                    // raising the limit does not silently reject extra players at the socket layer.
                    try
                    {
                        int farmhands = int.Parse(value, CultureInfo.InvariantCulture);
                        int slots = Math.Max(8, farmhands * 2);
                        GameInternals.Multiplayer.playerLimit = slots;
                        if (Game1.netWorldState?.Value != null)
                            Game1.netWorldState.Value.CurrentPlayerLimit = Math.Max(slots, farmhands);
                    }
                    catch
                    {
                        // World not initialised yet; the startup path sets the same values.
                    }
                    break;

                case "Plugins.AutoReload":
                    if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                        PluginPackageWatcher.Start();
                    else
                        PluginPackageWatcher.Stop();
                    break;

                case "Plugins.Profiling":
                case "Plugins.SlowOperationMs":
                case "Plugins.SlowAlertEnabled":
                case "Plugins.SlowAlertCount":
                case "Plugins.SlowAlertWindowSeconds":
                case "Plugins.ResourceQuotaEnabled":
                case "Plugins.CpuQuotaMsPerSecond":
                case "Plugins.AllocationQuotaMbPerMinute":
                case "Plugins.QuotaWindowSeconds":
                case "Plugins.QuotaConsecutiveWindows":
                case "Plugins.QuotaAutoDisable":
                    {
                        ServerConfig.PluginSection plugins = ServerConfig.Current.Plugins;
                        PluginProfiler.Configure(plugins.Profiling, plugins.SlowOperationMs,
                            plugins.SlowAlertEnabled, plugins.SlowAlertCount, plugins.SlowAlertWindowSeconds,
                            plugins.ResourceQuotaEnabled, plugins.CpuQuotaMsPerSecond,
                            plugins.AllocationQuotaMbPerMinute, plugins.QuotaWindowSeconds,
                            plugins.QuotaConsecutiveWindows, plugins.QuotaAutoDisable);
                        break;
                    }

                case "Remote.Enabled":
                    if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                        RemoteApi.Start();
                    else
                        RemoteApi.Stop();
                    break;

                case "Frp.Enabled":
                    if (!string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                        { try { FrpManager.Stop(out _); } catch { } }
                    break;
            }
        }

        // ---------------------------------------------------------------- definitions

        private static List<ServerSetting> Build()
        {
            var list = new List<ServerSetting>();

            void Add(
                string key,
                string group,
                string label,
                SettingKind kind,
                bool needsRestart,
                Func<ServerConfig, string> read,
                Action<ServerConfig, string> write,
                double min = double.MinValue,
                double max = double.MaxValue,
                bool required = true,
                string hint = "",
                params string[] choices)
            {
                list.Add(new ServerSetting
                {
                    Key = key,
                    Group = group,
                    Label = label,
                    Kind = kind,
                    NeedsRestart = needsRestart,
                    Minimum = min,
                    Maximum = max,
                    Required = required,
                    Hint = hint,
                    Choices = choices,
                    Read = () => read(ServerConfig.Current),
                    Write = value => write(ServerConfig.Current, value)
                });
            }

            int Int(string text) => int.Parse(text, CultureInfo.InvariantCulture);
            ulong Ulong(string text) => ulong.Parse(text, CultureInfo.InvariantCulture);
            double Double(string text) => double.Parse(text, CultureInfo.InvariantCulture);
            bool Bool(string text) => string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);

            // ------------------------------------------------------------ 网络
            Add("Network.Port", GroupNetwork, "端口", SettingKind.Integer, needsRestart: true,
                c => c.Network.Port.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Network.Port = Int(v), 1024, 65535,
                hint: "客户端连接使用的 UDP 端口");
            Add("Network.MaxConnections", GroupNetwork, "最大连接数", SettingKind.Integer, needsRestart: true,
                c => c.Network.MaxConnections.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Network.MaxConnections = Int(v), 1, 1024);
            Add("Network.ConnectionTimeoutSeconds", GroupNetwork, "连接超时（秒）", SettingKind.Decimal, needsRestart: true,
                c => c.Network.ConnectionTimeoutSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                (c, v) => c.Network.ConnectionTimeoutSeconds = (float)Double(v), 1, 600);
            Add("Network.PingIntervalSeconds", GroupNetwork, "Ping 间隔（秒）", SettingKind.Decimal, needsRestart: true,
                c => c.Network.PingIntervalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                (c, v) => c.Network.PingIntervalSeconds = (float)Double(v), 0.5, 600);
            Add("Network.MaximumTransmissionUnit", GroupNetwork, "MTU", SettingKind.Integer, needsRestart: true,
                c => c.Network.MaximumTransmissionUnit.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Network.MaximumTransmissionUnit = Int(v), 512, 65535);
            Add("Network.BandwidthWarnKBps", GroupNetwork, "带宽告警阈值（KB/s）", SettingKind.Integer, needsRestart: false,
                c => c.Network.BandwidthWarnKBps.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Network.BandwidthWarnKBps = Int(v), 0, 1000000,
                hint: "收发合计超过该值时写告警；0 = 关闭");

            // ------------------------------------------------------------ 世界与主机
            Add("World.FarmName", GroupWorld, "农场名", SettingKind.Text, needsRestart: true,
                c => c.World.FarmName, (c, v) => c.World.FarmName = v,
                hint: "仅新建世界时使用");
            Add("World.HostName", GroupWorld, "房主名", SettingKind.Text, needsRestart: true,
                c => c.World.HostName, (c, v) => c.World.HostName = v);
            Add("World.FarmType", GroupWorld, "农场类型", SettingKind.Integer, needsRestart: true,
                c => c.World.FarmType.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.World.FarmType = Int(v), 0, 6);
            Add("World.Seed", GroupWorld, "随机种子", SettingKind.Unsigned, needsRestart: true,
                c => c.World.Seed.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.World.Seed = Ulong(v), hint: "0 表示随机；仅新建世界时使用");
            Add("World.StartingCabins", GroupWorld, "初始小屋数", SettingKind.Integer, needsRestart: true,
                c => c.World.StartingCabins.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.World.StartingCabins = Int(v), 0, 32);
            Add("World.CabinsSeparate", GroupWorld, "小屋独立存档", SettingKind.Toggle, needsRestart: true,
                c => c.World.CabinsSeparate ? "true" : "false",
                (c, v) => c.World.CabinsSeparate = Bool(v),
                hint: "每个小屋使用独立存档；仅新建世界时生效");
            Add("World.MaxFarmhands", GroupWorld, "最大玩家数", SettingKind.Integer, needsRestart: false,
                c => c.World.MaxFarmhands.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.World.MaxFarmhands = Int(v), 1, 32,
                hint: "立即生效；新玩家加入时按此判断");
            Add("World.StarterParsnipSeeds", GroupWorld, "初始防风草种子", SettingKind.Integer, needsRestart: true,
                c => c.World.StarterParsnipSeeds.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.World.StarterParsnipSeeds = Int(v), 0, 999);

            Add("Host.AutoSleep", GroupWorld, "房主自动睡觉", SettingKind.Choice, needsRestart: false,
                c => c.Host.AutoSleep, (c, v) => c.Host.AutoSleep = v,
                hint: "off 从不 / players 等玩家睡 / always 到点强制",
                choices: new[] { "off", "players", "always" });
            Add("Host.SleepTime", GroupWorld, "强制睡觉时间", SettingKind.Integer, needsRestart: false,
                c => c.Host.SleepTime.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Host.SleepTime = Int(v), 600, 2600,
                hint: "游戏内时间 HHMM，AutoSleep=always 时使用");
            Add("Host.WelcomeMessage", GroupWorld, "欢迎语", SettingKind.Text, needsRestart: false,
                c => c.Host.WelcomeMessage, (c, v) => c.Host.WelcomeMessage = v, required: false,
                hint: "支持 {player} {farm} {online} {max}；留空关闭");
            Add("Host.Motd", GroupWorld, "公告 MOTD", SettingKind.Text, needsRestart: false,
                c => c.Host.Motd, (c, v) => c.Host.Motd = v, required: false,
                hint: "加入时发送，/motd 可查看；留空关闭");
            Add("Host.AnnounceJoinLeave", GroupWorld, "播报加入/离开", SettingKind.Toggle, needsRestart: false,
                c => c.Host.AnnounceJoinLeave ? "true" : "false",
                (c, v) => c.Host.AnnounceJoinLeave = Bool(v));

            Add("Paths.ContentPath", GroupWorld, "游戏 Content 路径", SettingKind.Text, needsRestart: true,
                c => c.Paths.ContentPath, (c, v) => c.Paths.ContentPath = v, required: false,
                hint: "留空自动探测；VALLEY_CONTENT_PATH 优先");
            Add("Paths.SavesDirectory", GroupWorld, "存档目录", SettingKind.Text, needsRestart: true,
                c => c.Paths.SavesDirectory, (c, v) => c.Paths.SavesDirectory = v);
            Add("Paths.WorldSave", GroupWorld, "启动世界", SettingKind.Text, needsRestart: true,
                c => c.Paths.WorldSave, (c, v) => c.Paths.WorldSave = v, required: false,
                hint: "存档文件夹名、new（新世界）或留空（最新）");
            Add("Paths.NextWorldSave", GroupWorld, "下次启动世界", SettingKind.Text, needsRestart: true,
                c => c.Paths.NextWorldSave, (c, v) => c.Paths.NextWorldSave = v, required: false,
                hint: "启动时优先载入并自动清空；世界页可一键设置");
            Add("Paths.AskForWorldOnStartup", GroupWorld, "启动时询问世界", SettingKind.Toggle, needsRestart: true,
                c => c.Paths.AskForWorldOnStartup ? "true" : "false",
                (c, v) => c.Paths.AskForWorldOnStartup = Bool(v),
                hint: "开 = 交互式终端启动时列出存档让操作员选择");

            // ------------------------------------------------------------ 日志与模拟
            Add("Logging.MinimumLevel", GroupInterface, "日志级别", SettingKind.Choice, needsRestart: false,
                c => c.Logging.MinimumLevel, (c, v) => c.Logging.MinimumLevel = v,
                hint: "命令行 --log-level/--verbose 的优先级更高",
                choices: new[] { "trace", "debug", "info", "warn", "error", "fatal", "off" });
            Add("Logging.File", GroupInterface, "写入日志文件", SettingKind.Toggle, needsRestart: false,
                c => c.Logging.File ? "true" : "false",
                (c, v) => c.Logging.File = Bool(v),
                hint: "按天写入 <日志目录>/server-YYYYMMDD.log");
            Add("Logging.Directory", GroupInterface, "日志目录", SettingKind.Text, needsRestart: false,
                c => c.Logging.Directory, (c, v) => c.Logging.Directory = v,
                hint: "相对路径按服务端目录解析");
            Add("Logging.KeepDays", GroupInterface, "日志保留天数", SettingKind.Integer, needsRestart: false,
                c => c.Logging.KeepDays.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Logging.KeepDays = Int(v), 1, 3650,
                hint: "超过天数的旧日志文件会在写入新一天时删除");
            Add("Logging.Audit", GroupInterface, "管理操作审计", SettingKind.Toggle, needsRestart: false,
                c => c.Logging.Audit ? "true" : "false",
                (c, v) => c.Logging.Audit = Bool(v),
                hint: "把 WebUI 的写操作记录到 logs/audit-YYYYMMDD.log");
            Add("Simulation.MillisecondsPerTenMinutes", GroupSimulation, "每 10 分钟耗时（毫秒）", SettingKind.Integer, needsRestart: false,
                c => c.Simulation.MillisecondsPerTenMinutes.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Simulation.MillisecondsPerTenMinutes = Int(v), 100, 3600000,
                hint: "越小时间流逝越快，7000 为默认节奏");
            Add("Simulation.AsyncSave", GroupSimulation, "异步存档", SettingKind.Toggle, needsRestart: false,
                c => c.Simulation.AsyncSave ? "true" : "false",
                (c, v) => c.Simulation.AsyncSave = Bool(v),
                hint: "开启后 save 命令在内存快照完成后立即返回，落盘在后台进行");
            Add("Simulation.AutosaveMinutes", GroupSimulation, "自动存档间隔（分钟）", SettingKind.Integer,
                needsRestart: false,
                c => c.Simulation.AutosaveMinutes.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Simulation.AutosaveMinutes = Int(v), 0, 1440,
                hint: "0 = 关闭；有玩家在线时每 N 分钟异步保存一次");
            Add("Console.Tui", GroupInterface, "界面模式", SettingKind.Choice, needsRestart: false,
                c => c.Console.Tui ? "TUI" : "CLI",
                (c, v) => c.Console.Tui = string.Equals(v, "TUI", StringComparison.OrdinalIgnoreCase),
                hint: "TUI 模式 = 全屏面板；CLI 模式 = 传统命令行（按 F6 可直接切换）",
                choices: new[] { "TUI", "CLI" });

            // ------------------------------------------------------------ 插件配置
            Add("Plugins.Enabled", GroupPlugins, "启用插件系统", SettingKind.Toggle, needsRestart: true,
                c => c.Plugins.Enabled ? "true" : "false",
                (c, v) => c.Plugins.Enabled = Bool(v));
            Add("Plugins.Directory", GroupPlugins, "插件目录", SettingKind.Text, needsRestart: true,
                c => c.Plugins.Directory, (c, v) => c.Plugins.Directory = v,
                hint: "单个插件的启用/禁用请到插件页面操作");
            Add("Plugins.Disabled", GroupPlugins, "已禁用插件", SettingKind.ReadOnly, needsRestart: false,
                c => c.Plugins.Disabled.Count == 0 ? "（无）" : string.Join(", ", c.Plugins.Disabled),
                (c, v) => { },
                hint: "在插件页（F2）启用/禁用，或 plugins enable/disable <名字>");
            Add("Plugins.RequireExplicitPermissions", GroupPlugins, "强制显式权限", SettingKind.Toggle,
                needsRestart: true,
                c => c.Plugins.RequireExplicitPermissions ? "true" : "false",
                (c, v) => c.Plugins.RequireExplicitPermissions = Bool(v),
                hint: "开启后，未声明 permissions 的插件会被拒绝加载");
            Add("Plugins.AutoReload", GroupPlugins, "自动热重载", SettingKind.Toggle, needsRestart: false,
                c => c.Plugins.AutoReload ? "true" : "false",
                (c, v) => c.Plugins.AutoReload = Bool(v),
                hint: "监视 plugins/*.vsp，文件变化后自动重载");
            Add("Plugins.CommandsPerMinute", GroupPlugins, "命令频率上限/分钟", SettingKind.Integer,
                needsRestart: false,
                c => c.Plugins.CommandsPerMinute.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.CommandsPerMinute = int.Parse(v, CultureInfo.InvariantCulture),
                min: 0, max: 100000,
                hint: "插件通过 API 执行服务器命令的频率；0 = 不限制");
            Add("Plugins.ChatsPerMinute", GroupPlugins, "聊天频率上限/分钟", SettingKind.Integer,
                needsRestart: false,
                c => c.Plugins.ChatsPerMinute.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.ChatsPerMinute = int.Parse(v, CultureInfo.InvariantCulture),
                min: 0, max: 100000,
                hint: "插件私聊/广播的频率；0 = 不限制");
            Add("Plugins.Profiling", GroupPlugins, "性能剖析", SettingKind.Toggle, needsRestart: false,
                c => c.Plugins.Profiling ? "true" : "false",
                (c, v) => c.Plugins.Profiling = Bool(v),
                hint: "采集插件事件/命令/任务/消息耗时（plugins profile 查看）");
            Add("Plugins.SlowOperationMs", GroupPlugins, "慢调用阈值(ms)", SettingKind.Integer, needsRestart: false,
                c => c.Plugins.SlowOperationMs.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.SlowOperationMs = int.Parse(v, CultureInfo.InvariantCulture),
                min: 1, max: 600000,
                hint: "超过该毫秒数计为慢调用，并保留最慢一次调用栈样本");
            Add("Plugins.SlowAlertEnabled", GroupPlugins, "慢调用告警", SettingKind.Toggle, needsRestart: false,
                c => c.Plugins.SlowAlertEnabled ? "true" : "false",
                (c, v) => c.Plugins.SlowAlertEnabled = Bool(v),
                hint: "窗口内慢调用超限时写 WARN 日志并在 plugins doctor 标红；依赖性能剖析");
            Add("Plugins.SlowAlertCount", GroupPlugins, "告警次数阈值", SettingKind.Integer, needsRestart: false,
                c => c.Plugins.SlowAlertCount.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.SlowAlertCount = int.Parse(v, CultureInfo.InvariantCulture),
                min: 1, max: 10000,
                hint: "同一活动在一个窗口内出现多少次慢调用时报警");
            Add("Plugins.SlowAlertWindowSeconds", GroupPlugins, "告警窗口(秒)", SettingKind.Integer, needsRestart: false,
                c => c.Plugins.SlowAlertWindowSeconds.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.SlowAlertWindowSeconds = int.Parse(v, CultureInfo.InvariantCulture),
                min: 1, max: 3600,
                hint: "滑动窗口；同时作为同一活动的告警冷却时间");
            Add("Plugins.ResourceQuotaEnabled", GroupPlugins, "资源配额", SettingKind.Toggle, needsRestart: false,
                c => c.Plugins.ResourceQuotaEnabled ? "true" : "false",
                (c, v) => c.Plugins.ResourceQuotaEnabled = Bool(v),
                hint: "按窗口统计每插件 CPU/分配量，超限写 WARN；依赖性能剖析");
            Add("Plugins.CpuQuotaMsPerSecond", GroupPlugins, "CPU 配额(ms/s)", SettingKind.Integer, needsRestart: false,
                c => c.Plugins.CpuQuotaMsPerSecond.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.CpuQuotaMsPerSecond = int.Parse(v, CultureInfo.InvariantCulture),
                min: 0, max: 100000,
                hint: "插件回调平均每秒耗时上限；0 = 不限制");
            Add("Plugins.AllocationQuotaMbPerMinute", GroupPlugins, "分配配额(MB/min)", SettingKind.Integer, needsRestart: false,
                c => c.Plugins.AllocationQuotaMbPerMinute.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.AllocationQuotaMbPerMinute = int.Parse(v, CultureInfo.InvariantCulture),
                min: 0, max: 100000,
                hint: "插件回调内托管分配速率上限；0 = 不限制");
            Add("Plugins.QuotaWindowSeconds", GroupPlugins, "配额窗口(秒)", SettingKind.Integer, needsRestart: false,
                c => c.Plugins.QuotaWindowSeconds.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.QuotaWindowSeconds = int.Parse(v, CultureInfo.InvariantCulture),
                min: 1, max: 3600,
                hint: "配额结算窗口长度");
            Add("Plugins.QuotaConsecutiveWindows", GroupPlugins, "熔断窗口数", SettingKind.Integer, needsRestart: false,
                c => c.Plugins.QuotaConsecutiveWindows.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Plugins.QuotaConsecutiveWindows = int.Parse(v, CultureInfo.InvariantCulture),
                min: 1, max: 100,
                hint: "连续多少个窗口超限后触发自动禁用");
            Add("Plugins.QuotaAutoDisable", GroupPlugins, "配额超限自动禁用", SettingKind.Toggle, needsRestart: false,
                c => c.Plugins.QuotaAutoDisable ? "true" : "false",
                (c, v) => c.Plugins.QuotaAutoDisable = Bool(v),
                hint: "连续超限时卸载插件（与错误熔断共用日志与状态）");
            Add("Plugins.RequireTrustedPackage", GroupPlugins, "强制可信哈希", SettingKind.Toggle, needsRestart: false,
                c => c.Plugins.RequireTrustedPackage ? "true" : "false",
                (c, v) => c.Plugins.RequireTrustedPackage = Bool(v),
                hint: "只加载 SHA-256 位于可信列表中的插件包（下一次加载/重载生效）");
            Add("Plugins.RequireSignedPackages", GroupPlugins, "强制包签名", SettingKind.Toggle, needsRestart: false,
                c => c.Plugins.RequireSignedPackages ? "true" : "false",
                (c, v) => c.Plugins.RequireSignedPackages = Bool(v),
                hint: "只加载带有有效 .sig 签名的插件包（需同时设置 SigningPublicKey）");
            Add("Plugins.SigningPublicKey", GroupPlugins, "签名公钥路径", SettingKind.Text, needsRestart: false,
                c => c.Plugins.SigningPublicKey, (c, v) => c.Plugins.SigningPublicKey = v,
                hint: "RSA 公钥 XML 路径；相对路径按服务端目录解析");

            Add("Backup.Enabled", GroupBackup, "自动备份", SettingKind.Toggle, needsRestart: false,
                c => c.Backup.Enabled ? "true" : "false",
                (c, v) => c.Backup.Enabled = Bool(v),
                hint: "开关；定时备份只在无人在线时执行，避免截到写了一半的存档");
            Add("Backup.OnStartup", GroupBackup, "启动时备份", SettingKind.Toggle, needsRestart: false,
                c => c.Backup.OnStartup ? "true" : "false",
                (c, v) => c.Backup.OnStartup = Bool(v),
                hint: "世界加载完成后立即备份一次");
            Add("Backup.IntervalMinutes", GroupBackup, "定时间隔（分钟）", SettingKind.Integer, needsRestart: false,
                c => c.Backup.IntervalMinutes.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Backup.IntervalMinutes = Int(v), 0, 1440,
                hint: "0 = 关闭定时备份；其余为两次备份的间隔");
            Add("Backup.Keep", GroupBackup, "保留份数", SettingKind.Integer, needsRestart: false,
                c => c.Backup.Keep.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Backup.Keep = Int(v), 1, 100,
                hint: "每个世界最多保留的 zip 数量，超出后删除最旧的");
            Add("Backup.Directory", GroupBackup, "备份目录", SettingKind.Text, needsRestart: false,
                c => c.Backup.Directory, (c, v) => c.Backup.Directory = v,
                hint: "相对路径按存档目录解析，也可填绝对路径");

            // ------------------------------------------------------------ 访问控制
            Add("Access.WhitelistEnabled", GroupAccess, "启用白名单", SettingKind.Toggle, needsRestart: false,
                c => c.Access.WhitelistEnabled ? "true" : "false",
                (c, v) => c.Access.WhitelistEnabled = Bool(v),
                hint: "开启后只有白名单内的玩家能加入；用 whitelist 命令维护名单");
            Add("Access.AfkTimeoutMinutes", GroupAccess, "挂机踢出（分钟）", SettingKind.Integer, needsRestart: false,
                c => c.Access.AfkTimeoutMinutes.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Access.AfkTimeoutMinutes = Int(v), 0, 1440,
                hint: "0 = 关闭；超时无活动会被踢出");
            Add("Access.AfkKickMessage", GroupAccess, "挂机踢出提示", SettingKind.Text, needsRestart: false,
                c => c.Access.AfkKickMessage, (c, v) => c.Access.AfkKickMessage = v, required: false,
                hint: "留空则不提示");

            // ------------------------------------------------------------ 远程控制
            Add("Remote.Enabled", GroupRemote, "启用 HTTP 接口", SettingKind.Toggle, needsRestart: false,
                c => c.Remote.Enabled ? "true" : "false",
                (c, v) => c.Remote.Enabled = Bool(v),
                hint: "本地 /health /metrics /status /command；改端口需重启");
            Add("Remote.BindAddress", GroupRemote, "监听地址", SettingKind.Text, needsRestart: true,
                c => c.Remote.BindAddress, (c, v) => c.Remote.BindAddress = v,
                hint: "默认 127.0.0.1，仅本机可访问");
            Add("Remote.Port", GroupRemote, "监听端口", SettingKind.Integer, needsRestart: true,
                c => c.Remote.Port.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Remote.Port = Int(v), 1024, 65535);

            // ------------------------------------------------------------ 诊断
            Add("Diagnostics.SlowTickMs", GroupDiagnostics, "慢 tick 阈值（毫秒）", SettingKind.Integer, needsRestart: false,
                c => c.Diagnostics.SlowTickMs.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Diagnostics.SlowTickMs = Int(v), 0, 60000,
                hint: "0 = 关闭；超过阈值的 tick 会写警告");
            Add("Diagnostics.SummarySeconds", GroupDiagnostics, "tick 统计间隔（秒）", SettingKind.Integer, needsRestart: false,
                c => c.Diagnostics.SummarySeconds.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Diagnostics.SummarySeconds = Int(v), 0, 3600,
                hint: "0 = 关闭定期汇总");
            Add("Diagnostics.TickBudgetMs", GroupDiagnostics, "tick 预算（毫秒）", SettingKind.Integer, needsRestart: false,
                c => c.Diagnostics.TickBudgetMs.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Diagnostics.TickBudgetMs = Int(v), 0, 60000,
                hint: "持续超出预算会触发降载；0 = 关闭");
            Add("Diagnostics.DegradeUnderLoad", GroupDiagnostics, "超预算自动降载", SettingKind.Toggle, needsRestart: false,
                c => c.Diagnostics.DegradeUnderLoad ? "true" : "false",
                (c, v) => c.Diagnostics.DegradeUnderLoad = Bool(v),
                hint: "降低快照/TUI 频率，隔帧更新空闲地图");

            // ------------------------------------------------------------ 更新
            Add("Maintenance.Enabled", GroupMaintenance, "定时维护重启", SettingKind.Toggle, needsRestart: false,
                c => c.Maintenance.Enabled ? "true" : "false",
                (c, v) => c.Maintenance.Enabled = Bool(v),
                hint: "到点后保存并重启；配合 --watchdog 或服务托管可自动拉起");
            Add("Maintenance.DailyRestartTime", GroupMaintenance, "每日重启时间", SettingKind.Text, needsRestart: false,
                c => c.Maintenance.DailyRestartTime, (c, v) => c.Maintenance.DailyRestartTime = v,
                hint: "本地时间 HHmm 或 HH:mm，例如 0400");
            Add("Maintenance.WarnMinutes", GroupMaintenance, "提前提醒（分钟）", SettingKind.Integer, needsRestart: false,
                c => c.Maintenance.WarnMinutes.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Maintenance.WarnMinutes = Int(v), 0, 1440,
                hint: "在 10/5/3/1 分钟等节点向游戏内广播；0 = 不提醒");

            Add("Update.Enabled", GroupUpdate, "检查更新", SettingKind.Toggle, needsRestart: false,
                c => c.Update.Enabled ? "true" : "false",
                (c, v) => c.Update.Enabled = Bool(v));
            Add("Update.Repository", GroupUpdate, "仓库 owner/repo", SettingKind.Text, needsRestart: false,
                c => c.Update.Repository, (c, v) => c.Update.Repository = v, required: false,
                hint: "例如 ValleyRain-Server/ValleyRain-Server-Core；仅提示，不自动更新");
            Add("Update.Source", GroupUpdate, "更新源", SettingKind.Choice, needsRestart: false,
                c => c.Update.Source, (c, v) => c.Update.Source = v,
                choices: new[] { "auto", "github", "gitee" });
            Add("Update.CheckOnStartup", GroupUpdate, "启动时检查", SettingKind.Toggle, needsRestart: false,
                c => c.Update.CheckOnStartup ? "true" : "false",
                (c, v) => c.Update.CheckOnStartup = Bool(v));

            // ------------------------------------------------------------ 樱花FRP
            Add("Frp.Enabled", GroupFrp, "启用 FRP", SettingKind.Toggle, needsRestart: false,
                c => c.Frp.Enabled ? "true" : "false",
                (c, v) => c.Frp.Enabled = Bool(v),
                hint: "启用后才能用 frp start 托管本地 frpc");
            Add("Frp.ExecutablePath", GroupFrp, "frpc 可执行文件", SettingKind.Text, needsRestart: false,
                c => c.Frp.ExecutablePath, (c, v) => c.Frp.ExecutablePath = v, required: false,
                hint: "frpc.exe 路径；相对路径按服务端目录解析");
            Add("Frp.ConfigPath", GroupFrp, "frpc 配置文件", SettingKind.Text, needsRestart: false,
                c => c.Frp.ConfigPath, (c, v) => c.Frp.ConfigPath = v,
                hint: "TOML/INI；可从樱花面板下载或 frp config save 生成");
            Add("Frp.AutoStart", GroupFrp, "随服务端启动", SettingKind.Toggle, needsRestart: false,
                c => c.Frp.AutoStart ? "true" : "false",
                (c, v) => c.Frp.AutoStart = Bool(v));
            Add("Frp.RestartOnExit", GroupFrp, "退出后自动重启", SettingKind.Toggle, needsRestart: false,
                c => c.Frp.RestartOnExit ? "true" : "false",
                (c, v) => c.Frp.RestartOnExit = Bool(v));
            Add("Frp.RestartDelaySeconds", GroupFrp, "重启延迟（秒）", SettingKind.Integer, needsRestart: false,
                c => c.Frp.RestartDelaySeconds.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Frp.RestartDelaySeconds = Int(v), 0, 600);
            Add("Frp.LocalAddress", GroupFrp, "本地转发地址", SettingKind.Text, needsRestart: false,
                c => c.Frp.LocalAddress, (c, v) => c.Frp.LocalAddress = v,
                hint: "应为 127.0.0.1");
            Add("Frp.LocalPort", GroupFrp, "本地转发端口", SettingKind.Integer, needsRestart: false,
                c => c.Frp.LocalPort.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Frp.LocalPort = Int(v), 0, 65535,
                hint: "0 = 跟随 Network.Port");
            Add("Frp.TunnelType", GroupFrp, "隧道类型", SettingKind.Choice, needsRestart: false,
                c => c.Frp.TunnelType, (c, v) => c.Frp.TunnelType = v,
                hint: "星露谷联机使用 udp", choices: new[] { "udp", "tcp" });
            Add("Frp.RemotePort", GroupFrp, "远程端口", SettingKind.Integer, needsRestart: false,
                c => c.Frp.RemotePort.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Frp.RemotePort = Int(v), 0, 65535,
                hint: "樱花面板固定的远程端口；0 = 模板占位");
            Add("Frp.NodeHost", GroupFrp, "节点地址", SettingKind.Text, needsRestart: false,
                c => c.Frp.NodeHost, (c, v) => c.Frp.NodeHost = v, required: false,
                hint: "仅用于生成模板");
            Add("Frp.NodePort", GroupFrp, "节点端口", SettingKind.Integer, needsRestart: false,
                c => c.Frp.NodePort.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Frp.NodePort = Int(v), 1, 65535);
            Add("Frp.DetectLoopback", GroupFrp, "回环检测", SettingKind.Toggle, needsRestart: false,
                c => c.Frp.DetectLoopback ? "true" : "false",
                (c, v) => c.Frp.DetectLoopback = Bool(v),
                hint: "检测到所有连接来自 127.0.0.1 时提示处于 FRP 后");
            Add("Frp.SakuraTunnelId", GroupFrp, "樱花隧道 ID", SettingKind.Integer, needsRestart: false,
                c => c.Frp.SakuraTunnelId.ToString(CultureInfo.InvariantCulture),
                (c, v) => c.Frp.SakuraTunnelId = Int(v), 0, 2000000000,
                hint: "樱花直连模式的隧道 ID；访问密钥请用 frp sakura 或 WebUI 设置");

            return list;
        }
    }
}
