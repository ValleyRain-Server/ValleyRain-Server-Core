#pragma warning disable SYSLIB0050

using System;
using System.IO;
using System.Text.Json;

namespace ValleyRain
{
    public static class ConfigLoader
    {
        public const string FileName = "config.json";

        private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public static string ConfigPath => InstanceContext.Resolve(FileName);

        /// <summary>
        /// Values as they exist in config.json, before environment variables and command line
        /// overrides are applied. They are written back on save unless the operator edited the
        /// key at runtime, so starting once with <c>VALLEY_CONTENT_PATH</c>, <c>--port</c> or
        /// <c>--saves-dir</c> never locks the file to this machine's paths or to a one-off port.
        /// </summary>
        private sealed class FileBaseline
        {
            public int Port { get; init; } = 24642;
            public string ContentPath { get; init; } = "";
            public string SavesDirectory { get; init; } = "saves";
            public string WorldSave { get; init; } = "";
            public string RemoteToken { get; init; } = "";
            public string FrpToken { get; init; } = "";
            public string SakuraAccessKey { get; init; } = "";
        }

        private static FileBaseline baseline = new();
        private static readonly object saveSync = new();
        private static readonly System.Collections.Generic.HashSet<string> editedKeys =
            new(StringComparer.OrdinalIgnoreCase);

        [ThreadStatic]
        private static FileBaseline? scopedBaseline;

        [ThreadStatic]
        private static System.Collections.Generic.HashSet<string>? scopedEditedKeys;

        private static FileBaseline ActiveBaseline => scopedBaseline ?? baseline;

        private static System.Collections.Generic.HashSet<string> ActiveEditedKeys
        {
            get
            {
                if (InstanceContext.IsThreadScoped)
                    return scopedEditedKeys ??= new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                return editedKeys;
            }
        }

        /// <summary>Marks a key as explicitly changed at runtime so <see cref="Save"/> persists it.</summary>
        public static void MarkEdited(string key)
        {
            if (InstanceContext.IsThreadScoped)
            {
                ActiveEditedKeys.Add(key);
                return;
            }
            lock (saveSync)
                editedKeys.Add(key);
        }

        public static ServerConfig Load(string[] args)
        {
            ServerConfig config = LoadOrCreate(ConfigPath);
            CaptureBaseline(config);
            ApplyEnvironmentOverrides(config);
            ApplyCommandLineOverrides(config, args);
            Normalize(config);
            Validate(config);
            ServerConfig.Current = config;
            Log.ConfigureFromConfig(config.Logging.MinimumLevel);
            Log.ConfigureFile(config.Logging.File, config.Logging.Directory, config.Logging.KeepDays);
            LogEffectiveConfig(config);
            return config;
        }

        /// <summary>
        /// Loads <c>config.json</c> for tooling (the panel's offline WebUI) without touching the
        /// process-wide log configuration or environment/CLI overrides.
        /// </summary>
        internal static ServerConfig LoadForTools()
        {
            ServerConfig config;
            if (!File.Exists(ConfigPath))
            {
                config = new ServerConfig();
            }
            else
            {
                try
                {
                    config = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(ConfigPath), ReadOptions)
                             ?? new ServerConfig();
                }
                catch
                {
                    config = new ServerConfig();
                }
            }

            CaptureBaseline(config);
            Normalize(config);
            Validate(config);
            return config;
        }

        private static void CaptureBaseline(ServerConfig config)
        {
            var captured = new FileBaseline
            {
                Port = config.Network?.Port ?? 24642,
                ContentPath = config.Paths?.ContentPath ?? "",
                SavesDirectory = config.Paths?.SavesDirectory ?? "saves",
                WorldSave = config.Paths?.WorldSave ?? "",
                RemoteToken = config.Remote?.Token ?? "",
                FrpToken = config.Frp?.Token ?? "",
                SakuraAccessKey = config.Frp?.SakuraAccessKey ?? ""
            };

            if (InstanceContext.IsThreadScoped)
            {
                // Offline panel requests keep their own baseline/edited set per thread so two
                // instances served concurrently cannot wipe each other's pending edits.
                scopedEditedKeys = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                scopedBaseline = captured;
                return;
            }

            lock (saveSync)
            {
                editedKeys.Clear();
                baseline = captured;
            }
        }

        /// <summary>Serializes the current config with secrets blanked, for export/download.</summary>
        public static string ExportJson()
        {
            string json = JsonSerializer.Serialize(ServerConfig.Current, WriteOptions);
            ServerConfig copy = JsonSerializer.Deserialize<ServerConfig>(json, ReadOptions) ?? new ServerConfig();
            copy.Remote.Token = "";
            copy.Frp.Token = "";
            copy.Frp.SakuraAccessKey = "";
            copy.ModMarket.NexusApiKey = "";
            copy.ModMarket.CurseForgeApiKey = "";
            return JsonSerializer.Serialize(copy, WriteOptions);
        }

        /// <summary>Imports config JSON, backs up the current file, and applies it at runtime.</summary>
        public static bool ImportJson(string json, out string message, bool configureLogging = true)
        {
            lock (saveSync)
                return ImportJsonCore(json, out message, configureLogging);
        }

        private static bool ImportJsonCore(string json, out string message, bool configureLogging)
        {
            message = "";
            try
            {
                ServerConfig? imported = JsonSerializer.Deserialize<ServerConfig>(json, ReadOptions);
                if (imported == null)
                {
                    message = "配置 JSON 为空或无法解析。";
                    return false;
                }

                Normalize(imported);
                Validate(imported);

                // Exported configs blank secrets; keep the current ones unless the import
                // explicitly provides replacements.
                if (string.IsNullOrWhiteSpace(imported.Remote.Token))
                    imported.Remote.Token = ServerConfig.Current.Remote.Token;
                if (string.IsNullOrWhiteSpace(imported.Frp.Token))
                    imported.Frp.Token = ServerConfig.Current.Frp.Token;
                if (string.IsNullOrWhiteSpace(imported.Frp.SakuraAccessKey))
                    imported.Frp.SakuraAccessKey = ServerConfig.Current.Frp.SakuraAccessKey;
                if (string.IsNullOrWhiteSpace(imported.ModMarket.NexusApiKey))
                    imported.ModMarket.NexusApiKey = ServerConfig.Current.ModMarket.NexusApiKey;
                if (string.IsNullOrWhiteSpace(imported.ModMarket.CurseForgeApiKey))
                    imported.ModMarket.CurseForgeApiKey = ServerConfig.Current.ModMarket.CurseForgeApiKey;

                if (!WriteConfigFile(imported, out string backupPath, out string error))
                {
                    message = error;
                    return false;
                }

                CaptureBaseline(imported);
                if (configureLogging)
                {
                    ApplyEnvironmentOverrides(imported);
                    Log.ConfigureFromConfig(imported.Logging.MinimumLevel);
                    Log.ConfigureFile(imported.Logging.File, imported.Logging.Directory, imported.Logging.KeepDays);
                }
                ServerConfig.Current = imported;
                message = $"配置已导入，旧配置备份：{backupPath}";
                return true;
            }
            catch (Exception ex)
            {
                message = $"导入失败：{ex.Message}";
                return false;
            }
        }

        /// <summary>Restores built-in defaults (with a backup of the current file).</summary>
        public static bool ResetToDefaults(out string message, bool configureLogging = true)
        {
            lock (saveSync)
                return ResetToDefaultsCore(out message, configureLogging);
        }

        private static bool ResetToDefaultsCore(out string message, bool configureLogging)
        {
            message = "";
            try
            {
                var defaults = new ServerConfig();
                Normalize(defaults);
                Validate(defaults);
                if (!WriteConfigFile(defaults, out string backupPath, out string error))
                {
                    message = error;
                    return false;
                }

                CaptureBaseline(defaults);
                ServerConfig.Current = defaults;
                if (configureLogging)
                {
                    Log.ConfigureFromConfig(defaults.Logging.MinimumLevel);
                    Log.ConfigureFile(defaults.Logging.File, defaults.Logging.Directory, defaults.Logging.KeepDays);
                }
                message = $"已恢复默认配置，旧配置备份：{backupPath}";
                return true;
            }
            catch (Exception ex)
            {
                message = $"恢复默认失败：{ex.Message}";
                return false;
            }
        }

        private static bool WriteConfigFile(ServerConfig config, out string backupPath, out string error)
        {
            backupPath = ConfigPath + ".import-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            error = "";
            try
            {
                if (File.Exists(ConfigPath))
                    File.Copy(ConfigPath, backupPath, overwrite: true);

                string tempPath = ConfigPath + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(tempPath, JsonSerializer.Serialize(config, WriteOptions));
                    if (File.Exists(ConfigPath))
                        File.Replace(tempPath, ConfigPath, null, ignoreMetadataErrors: true);
                    else
                        File.Move(tempPath, ConfigPath);
                    return true;
                }
                catch
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }
            }
            catch (Exception ex)
            {
                error = $"写入 config.json 失败：{ex.Message}";
                return false;
            }
        }

        public static bool Save()
        {
            lock (saveSync)
            {
                ServerConfig config = ServerConfig.Current;
                System.Collections.Generic.HashSet<string> edited = ActiveEditedKeys;
                FileBaseline activeBaseline = ActiveBaseline;
                string tempPath = "";
                try
                {
                    // Work on a copy so concurrent readers never observe temporarily reverted
                    // runtime overrides while the file is being prepared.
                    string currentJson = JsonSerializer.Serialize(config, WriteOptions);
                    ServerConfig written = JsonSerializer.Deserialize<ServerConfig>(currentJson, ReadOptions) ?? config;
                    Normalize(written);

                    if (!edited.Contains("Paths.ContentPath"))
                        written.Paths.ContentPath = activeBaseline.ContentPath;
                    if (!edited.Contains("Paths.SavesDirectory"))
                        written.Paths.SavesDirectory = activeBaseline.SavesDirectory;
                    if (!edited.Contains("Network.Port"))
                        written.Network.Port = activeBaseline.Port;
                    if (!edited.Contains("Paths.WorldSave"))
                        written.Paths.WorldSave = activeBaseline.WorldSave;
                    // Secrets supplied through environment variables must never be written to disk
                    // unless the operator explicitly changed them at runtime.
                    if (!edited.Contains("Remote.Token"))
                        written.Remote.Token = activeBaseline.RemoteToken;
                    if (!edited.Contains("Frp.Token"))
                        written.Frp.Token = activeBaseline.FrpToken;
                    if (!edited.Contains("Frp.SakuraAccessKey"))
                        written.Frp.SakuraAccessKey = activeBaseline.SakuraAccessKey;

                    // Write to a unique temporary file first so a crash or a concurrent save cannot
                    // leave a truncated config.json behind. The previous file is kept as .bak.
                    string json = JsonSerializer.Serialize(written, WriteOptions);
                    tempPath = ConfigPath + ".tmp-" + Guid.NewGuid().ToString("N");
                    File.WriteAllText(tempPath, json);

                    if (File.Exists(ConfigPath))
                    {
                        string backupPath = ConfigPath + ".bak";
                        try
                        {
                            File.Replace(tempPath, ConfigPath, backupPath, ignoreMetadataErrors: true);
                        }
                        catch (Exception)
                        {
                            // File.Replace can fail across some filesystems; fall back to a copy+move.
                            try { File.Copy(ConfigPath, backupPath, overwrite: true); } catch { }
                            File.Move(tempPath, ConfigPath, overwrite: true);
                        }
                    }
                    else
                    {
                        File.Move(tempPath, ConfigPath);
                    }
                    tempPath = "";

                    var updatedBaseline = new FileBaseline
                    {
                        Port = written.Network.Port,
                        ContentPath = written.Paths.ContentPath,
                        SavesDirectory = written.Paths.SavesDirectory,
                        WorldSave = written.Paths.WorldSave,
                        RemoteToken = written.Remote.Token,
                        FrpToken = written.Frp.Token,
                        SakuraAccessKey = written.Frp.SakuraAccessKey
                    };
                    if (InstanceContext.IsThreadScoped)
                        scopedBaseline = updatedBaseline;
                    else
                        baseline = updatedBaseline;
                    return true;
                }
                catch (Exception ex)
                {
                    if (tempPath.Length > 0)
                    {
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    }
                    Log.Warn("Config", $"Could not write {ConfigPath}: {ex.Message}");
                    return false;
                }
            }
        }

        private static ServerConfig LoadOrCreate(string path)
        {
            if (!File.Exists(path))
            {
                var defaults = new ServerConfig();
                try
                {
                    File.WriteAllText(path, JsonSerializer.Serialize(defaults, WriteOptions));
                    Log.Info("Config", $"Wrote default configuration to {path}");
                }
                catch (Exception ex)
                {
                    Log.Warn("Config", $"Could not write default configuration to {path}: {ex.Message}");
                }
                return defaults;
            }

            try
            {
                string json = File.ReadAllText(path);
                ServerConfig? loaded = JsonSerializer.Deserialize<ServerConfig>(json, ReadOptions);
                if (loaded == null)
                {
                    Log.Warn("Config", $"{path} contained no configuration object; using defaults.");
                    return new ServerConfig();
                }
                Log.Info("Config", $"Loaded configuration from {path}");
                return loaded;
            }
            catch (Exception ex)
            {
                Log.Error("Config", $"Failed to read {path}: {ex.Message}");
                Log.Warn("Config", "Using built-in defaults; fix the file and restart to apply it.");
                return new ServerConfig();
            }
        }

        private static void ApplyEnvironmentOverrides(ServerConfig config)
        {
            string? contentPath = Environment.GetEnvironmentVariable("VALLEY_CONTENT_PATH");
            if (!string.IsNullOrWhiteSpace(contentPath))
                config.Paths.ContentPath = contentPath!;

            string? savesPath = Environment.GetEnvironmentVariable("VALLEY_SAVES_PATH");
            if (!string.IsNullOrWhiteSpace(savesPath))
                config.Paths.SavesDirectory = savesPath!;

            // Secrets can be supplied without being persisted to config.json.
            string? remoteToken = Environment.GetEnvironmentVariable("VALLEY_REMOTE_TOKEN");
            if (remoteToken != null)
                config.Remote.Token = remoteToken.Trim();

            string? frpToken = Environment.GetEnvironmentVariable("VALLEY_FRP_TOKEN");
            if (frpToken != null)
                config.Frp.Token = frpToken.Trim();

            string? sakuraKey = Environment.GetEnvironmentVariable("VALLEY_SAKURA_ACCESS_KEY");
            if (sakuraKey != null)
                config.Frp.SakuraAccessKey = sakuraKey.Trim();
        }

        private static void ApplyCommandLineOverrides(ServerConfig config, string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[i + 1], out int port) && port is >= 1024 and <= 65535)
                        config.Network.Port = port;
                    else
                        Log.Warn("Config", $"Ignoring invalid --port '{args[i + 1]}'; keeping {config.Network.Port}.");
                }
                else if (string.Equals(args[i], "--saves-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    config.Paths.SavesDirectory = args[i + 1];
                }
            }
        }

        private static void Normalize(ServerConfig config)
        {
            config.Network ??= new ServerConfig.NetworkSection();
            config.World ??= new ServerConfig.WorldSection();
            config.Simulation ??= new ServerConfig.SimulationSection();
            config.Paths ??= new ServerConfig.PathsSection();
            config.Logging ??= new ServerConfig.LoggingSection();
            config.Host ??= new ServerConfig.HostSection();
            config.Plugins ??= new ServerConfig.PluginSection();
            config.Smapi ??= new ServerConfig.SmapiSection();
            config.ModMarket ??= new ServerConfig.ModMarketSection();
            config.Console ??= new ServerConfig.ConsoleSection();
            config.Backup ??= new ServerConfig.BackupSection();
            config.Access ??= new ServerConfig.AccessSection();
            config.Remote ??= new ServerConfig.RemoteSection();
            config.Diagnostics ??= new ServerConfig.DiagnosticsSection();
            config.Maintenance ??= new ServerConfig.MaintenanceSection();
            config.Update ??= new ServerConfig.UpdateSection();
            config.Frp ??= new ServerConfig.FrpSection();

            config.World.FarmName = config.World.FarmName?.Trim() ?? "";
            config.World.HostName = config.World.HostName?.Trim() ?? "";
            config.Paths.ContentPath = config.Paths.ContentPath?.Trim() ?? "";
            config.Paths.SavesDirectory = config.Paths.SavesDirectory?.Trim() ?? "";
            config.Paths.SaveDirectory = null; // drop obsolete field on save

            config.Host.AutoSleep = (config.Host.AutoSleep ?? "players").Trim().ToLowerInvariant();
            config.Host.WelcomeMessage = config.Host.WelcomeMessage?.Trim() ?? "";
            config.Host.Motd = config.Host.Motd?.Trim() ?? "";
            config.Plugins.Directory = config.Plugins.Directory?.Trim() ?? "plugins";
            config.Plugins.Disabled = (config.Plugins.Disabled ?? new System.Collections.Generic.List<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            config.Access.Whitelist = (config.Access.Whitelist ?? new System.Collections.Generic.List<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            config.Access.AfkKickMessage = config.Access.AfkKickMessage?.Trim() ?? "你已挂机太久，已被服务器移出。";

            config.Remote.BindAddress = NormalizeBindAddress(config.Remote.BindAddress);
            config.Remote.Token = config.Remote.Token?.Trim() ?? "";
            config.Update.Repository = config.Update.Repository?.Trim() ?? "";
            config.Update.Source = (config.Update.Source ?? "auto").Trim().ToLowerInvariant();

            config.Maintenance.DailyRestartTime = string.IsNullOrWhiteSpace(config.Maintenance.DailyRestartTime)
                ? "0400"
                : config.Maintenance.DailyRestartTime.Trim();

            config.Frp.ExecutablePath = config.Frp.ExecutablePath?.Trim() ?? "";
            config.Frp.ConfigPath = string.IsNullOrWhiteSpace(config.Frp.ConfigPath) ? "frp/frpc.toml" : config.Frp.ConfigPath.Trim();
            config.Frp.LocalAddress = string.IsNullOrWhiteSpace(config.Frp.LocalAddress) ? "127.0.0.1" : config.Frp.LocalAddress.Trim();
            config.Frp.TunnelType = (config.Frp.TunnelType ?? "udp").Trim().ToLowerInvariant();
            config.Frp.NodeHost = config.Frp.NodeHost?.Trim() ?? "";
            config.Frp.Token = config.Frp.Token?.Trim() ?? "";
            config.Frp.SakuraAccessKey = config.Frp.SakuraAccessKey?.Trim() ?? "";

            config.ModMarket.NexusApiKey = config.ModMarket.NexusApiKey?.Trim() ?? "";
            config.ModMarket.CurseForgeApiKey = config.ModMarket.CurseForgeApiKey?.Trim() ?? "";
            config.ModMarket.TrashDirectory = string.IsNullOrWhiteSpace(config.ModMarket.TrashDirectory)
                ? ".trash"
                : config.ModMarket.TrashDirectory.Trim();

            string catalogSource = (config.ModMarket.CatalogSource ?? "").Trim().ToLowerInvariant();
            config.ModMarket.CatalogSource = catalogSource switch
            {
                "gitee" => "gitee",
                "official" or "api" or "key" => "official",
                _ => "github"
            };

            // Keep a usable GitHub URL even when the field is blanked in config.json.
            config.ModMarket.CatalogGithubUrl = string.IsNullOrWhiteSpace(config.ModMarket.CatalogGithubUrl)
                ? new ServerConfig.ModMarketSection().CatalogGithubUrl
                : config.ModMarket.CatalogGithubUrl.Trim();
            config.ModMarket.CatalogGiteeUrl = (config.ModMarket.CatalogGiteeUrl ?? "").Trim();
            if (config.ModMarket.CatalogSource == "gitee" && config.ModMarket.CatalogGiteeUrl.Length == 0)
                config.ModMarket.CatalogSource = "github";

            config.ModMarket.NexusCatalogGithubUrl = string.IsNullOrWhiteSpace(config.ModMarket.NexusCatalogGithubUrl)
                ? new ServerConfig.ModMarketSection().NexusCatalogGithubUrl
                : config.ModMarket.NexusCatalogGithubUrl.Trim();
            config.ModMarket.NexusCatalogGiteeUrl = (config.ModMarket.NexusCatalogGiteeUrl ?? "").Trim();
        }

        /// <summary>
        /// Remote.BindAddress must be an IP literal or an HttpListener wildcard; arbitrary host
        /// names are rejected so the panel's reverse proxy can never be pointed at a remote host.
        /// </summary>
        private static string NormalizeBindAddress(string? raw)
        {
            string value = (raw ?? "").Trim();
            if (value.Length == 0)
                return "127.0.0.1";
            if (value is "*" or "+" or "localhost")
                return value;

            string candidate = value.Trim('[', ']');
            if (System.Net.IPAddress.TryParse(candidate, out System.Net.IPAddress? parsed))
            {
                if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                    return $"[{parsed}]";
                return parsed.ToString();
            }

            Log.Warn("Config", $"Remote.BindAddress = \"{raw}\" 不是有效的 IP 或通配符（*、+、localhost），已回退为 127.0.0.1。");
            return "127.0.0.1";
        }

        private static void Validate(ServerConfig config)
        {
            ServerConfig.NetworkSection network = config.Network;
            network.Port = RequireRange("Network.Port", network.Port, 1024, 65535, 24642);
            network.MaxConnections = RequireRange("Network.MaxConnections", network.MaxConnections, 1, 1024, 16);
            network.ConnectionTimeoutSeconds = RequireRange("Network.ConnectionTimeoutSeconds", network.ConnectionTimeoutSeconds, 1f, 600f, 30f);
            network.PingIntervalSeconds = RequireRange("Network.PingIntervalSeconds", network.PingIntervalSeconds, 0.5f, 600f, 5f);
            network.MaximumTransmissionUnit = RequireRange("Network.MaximumTransmissionUnit", network.MaximumTransmissionUnit, 512, 65535, 1200);
            network.BandwidthWarnKBps = RequireRange("Network.BandwidthWarnKBps", network.BandwidthWarnKBps, 0, 1_000_000, 0);

            ServerConfig.WorldSection world = config.World;
            world.FarmType = RequireRange("World.FarmType", world.FarmType, 0, 6, 0);
            world.FarmName = RequireText("World.FarmName", world.FarmName, "HeadlessFarm");
            world.HostName = RequireText("World.HostName", world.HostName, "Host");
            world.StartingCabins = RequireRange("World.StartingCabins", world.StartingCabins, 0, 32, 4);
            world.MaxFarmhands = RequireRange("World.MaxFarmhands", world.MaxFarmhands, 1, 32, 4);
            world.StarterParsnipSeeds = RequireRange("World.StarterParsnipSeeds", world.StarterParsnipSeeds, 0, 999, 15);

            config.Simulation.MillisecondsPerTenMinutes = RequireRange(
                "Simulation.MillisecondsPerTenMinutes", config.Simulation.MillisecondsPerTenMinutes, 100, 3600000, 7000);

            config.Paths.SavesDirectory = RequireText("Paths.SavesDirectory", config.Paths.SavesDirectory, "saves");

            config.Host.SleepTime = RequireRange("Host.SleepTime", config.Host.SleepTime, 600, 2600, 2400);
            if (config.Host.AutoSleep is not ("off" or "players" or "always"))
            {
                Log.Warn("Config", $"Host.AutoSleep = \"{config.Host.AutoSleep}\" is invalid (off/players/always); using \"players\".");
                config.Host.AutoSleep = "players";
            }

            config.Plugins.Directory = RequireText("Plugins.Directory", config.Plugins.Directory, "plugins");

            config.Access.AfkTimeoutMinutes = RequireRange(
                "Access.AfkTimeoutMinutes", config.Access.AfkTimeoutMinutes, 0, 1440, 0);

            config.Remote.Port = RequireRange("Remote.Port", config.Remote.Port, 1024, 65535, 24643);
            config.Remote.BindAddress = NormalizeBindAddress(
                RequireText("Remote.BindAddress", config.Remote.BindAddress, "127.0.0.1"));

            config.Diagnostics.SlowTickMs = RequireRange(
                "Diagnostics.SlowTickMs", config.Diagnostics.SlowTickMs, 0, 60_000, 50);
            config.Diagnostics.SummarySeconds = RequireRange(
                "Diagnostics.SummarySeconds", config.Diagnostics.SummarySeconds, 0, 3600, 60);
            config.Diagnostics.TickBudgetMs = RequireRange(
                "Diagnostics.TickBudgetMs", config.Diagnostics.TickBudgetMs, 0, 60_000, 12);

            if (config.Update.Source is not ("auto" or "github" or "gitee"))
            {
                Log.Warn("Config", $"Update.Source = \"{config.Update.Source}\" is invalid (auto/github/gitee); using \"auto\".");
                config.Update.Source = "auto";
            }

            config.Frp.LocalPort = RequireRange("Frp.LocalPort", config.Frp.LocalPort, 0, 65535, 0);
            config.Frp.RemotePort = RequireRange("Frp.RemotePort", config.Frp.RemotePort, 0, 65535, 0);
            config.Frp.NodePort = RequireRange("Frp.NodePort", config.Frp.NodePort, 1, 65535, 7000);
            config.Frp.RestartDelaySeconds = RequireRange("Frp.RestartDelaySeconds", config.Frp.RestartDelaySeconds, 0, 600, 5);
            config.Frp.SakuraTunnelId = RequireRange("Frp.SakuraTunnelId", config.Frp.SakuraTunnelId, 0, 2_000_000_000, 0);
            config.ModMarket.UpdateCheckHours = RequireRange(
                "ModMarket.UpdateCheckHours", config.ModMarket.UpdateCheckHours, 0, 168, 6);
            config.ModMarket.MaxDownloadMB = RequireRange(
                "ModMarket.MaxDownloadMB", config.ModMarket.MaxDownloadMB, 1, 4096, 200);
            if (config.Frp.TunnelType is not ("udp" or "tcp"))
            {
                Log.Warn("Config", $"Frp.TunnelType = \"{config.Frp.TunnelType}\" is invalid (udp/tcp); using \"udp\".");
                config.Frp.TunnelType = "udp";
            }
        }

        private static int RequireRange(string key, int value, int min, int max, int fallback)
        {
            if (value < min || value > max)
            {
                Log.Warn("Config", $"{key} = {value} is outside [{min}, {max}]; using {fallback}.");
                return fallback;
            }
            return value;
        }

        private static float RequireRange(string key, float value, float min, float max, float fallback)
        {
            if (float.IsNaN(value) || value < min || value > max)
            {
                Log.Warn("Config", $"{key} = {value} is outside [{min}, {max}]; using {fallback}.");
                return fallback;
            }
            return value;
        }

        private static string RequireText(string key, string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                Log.Warn("Config", $"{key} is empty; using \"{fallback}\".");
                return fallback;
            }
            return value;
        }

        private static void LogEffectiveConfig(ServerConfig config)
        {
            ServerConfig.NetworkSection network = config.Network;
            ServerConfig.WorldSection world = config.World;
            string contentPath = string.IsNullOrWhiteSpace(config.Paths.ContentPath) ? "(auto)" : config.Paths.ContentPath;

            Log.Info("Config", "Effective configuration:");
            Log.Info("Config", $"  Network     Port={network.Port} MaxConnections={network.MaxConnections} " +
                              $"Timeout={network.ConnectionTimeoutSeconds}s Ping={network.PingIntervalSeconds}s MTU={network.MaximumTransmissionUnit}");
            Log.Info("Config", $"  World       FarmType={world.FarmType} FarmName={world.FarmName} HostName={world.HostName} " +
                              $"Seed={world.Seed} StartingCabins={world.StartingCabins} MaxFarmhands={world.MaxFarmhands}");
            Log.Info("Config", $"  Simulation  MillisecondsPerTenMinutes={config.Simulation.MillisecondsPerTenMinutes}");
            Log.Info("Config", $"  Paths       ContentPath={contentPath} SavesDirectory={config.Paths.ResolveSavesRoot()}");
            Log.Info("Config", $"  Host        AutoSleep={config.Host.AutoSleep} SleepTime={config.Host.SleepTime} " +
                              $"AnnounceJoinLeave={config.Host.AnnounceJoinLeave} Motd={(!string.IsNullOrEmpty(config.Host.Motd) ? "set" : "empty")}");
            Log.Info("Config", $"  Plugins     Enabled={config.Plugins.Enabled} Directory={config.Plugins.ResolvePluginsRoot()} " +
                              $"Disabled={(config.Plugins.Disabled.Count > 0 ? string.Join(",", config.Plugins.Disabled) : "none")}");
            Log.Info("Config", $"  ModMarket   Enabled={config.ModMarket.Enabled} " +
                              $"NexusKey={(!string.IsNullOrWhiteSpace(config.ModMarket.NexusApiKey) ? "set" : "empty")} " +
                              $"CurseForgeKey={(!string.IsNullOrWhiteSpace(config.ModMarket.CurseForgeApiKey) ? "set" : "empty")} " +
                              $"UpdateCheckHours={config.ModMarket.UpdateCheckHours}");
            Log.Info("Config", $"  Logging     MinimumLevel={Log.MinimumLevel}{(Log.LevelLockedByOverride ? " (override)" : "")}");
        }
    }
}
