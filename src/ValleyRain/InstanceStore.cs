#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ValleyRain
{
    /// <summary>Persistent metadata for one server instance (<c>instances/&lt;id&gt;/instance.json</c>).</summary>
    internal sealed class InstanceMetadata
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>Ports and Remote API settings read from an instance's <c>config.json</c>.</summary>
    internal sealed class InstanceRuntimeConfig
    {
        public string Id { get; init; } = "";
        public string Root { get; init; } = "";
        public int GamePort { get; init; } = 24642;
        public int RemotePort { get; init; } = 24647;
        public bool RemoteEnabled { get; init; } = true;
        public string RemoteBindAddress { get; init; } = "127.0.0.1";
        public string RemoteToken { get; init; } = "";
    }

    /// <summary>
    /// Manages the <c>instances/</c> folder: legacy root data migration, instance metadata,
    /// port allocation, create/copy/delete and PID bookkeeping shared by server and panel.
    /// </summary>
    internal static class InstanceStore
    {
        private static readonly object Sync = new();

        private static readonly JsonSerializerOptions MetaReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly JsonSerializerOptions MetaWriteOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private static readonly JsonSerializerOptions ConfigReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly JsonSerializerOptions ConfigWriteOptions = new()
        {
            WriteIndented = true
        };

        private static readonly List<string> PendingMessages = new();

        public static string InstancesRoot => Path.Combine(InstanceContext.SharedRoot, "instances");

        public static string TrashRoot => Path.Combine(InstancesRoot, ".trash");

        /// <summary>Startup notes (migration, selected instance); drained by the caller after logging starts.</summary>
        public static IReadOnlyList<string> DrainStartupMessages()
        {
            lock (PendingMessages)
            {
                string[] messages = PendingMessages.ToArray();
                PendingMessages.Clear();
                return messages;
            }
        }

        private static void Note(string message)
        {
            lock (PendingMessages)
                PendingMessages.Add(message);
        }

        public static string GetInstanceRoot(string id) => Path.Combine(InstancesRoot, id);

        public static string GetConfigPath(string id) => Path.Combine(GetInstanceRoot(id), "config.json");

        public static string GetMetaPath(string id) => Path.Combine(GetInstanceRoot(id), "instance.json");

        public static string GetLogDirectory(string id) => Path.Combine(GetInstanceRoot(id), "logs");

        public static bool IsValidId(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 32)
                return false;
            if (id is "." or ".." || id.StartsWith(".", StringComparison.Ordinal))
                return false;

            foreach (char ch in id)
            {
                bool ok = (ch >= 'a' && ch <= 'z') ||
                          (ch >= 'A' && ch <= 'Z') ||
                          (ch >= '0' && ch <= '9') ||
                          ch == '-' || ch == '_';
                if (!ok)
                    return false;
            }

            return true;
        }

        /// <summary>Creates the instances folder and migrates legacy root data into <c>instances/default</c>.</summary>
        public static void EnsureStore()
        {
            lock (Sync)
            {
                Directory.CreateDirectory(InstancesRoot);
                MigrateLegacyIfNeeded();
            }
        }

        /// <summary>Resolves <c>--instance</c> (or default), creating the default instance on a fresh install.</summary>
        public static void SelectForServer(string[] args)
        {
            EnsureStore();

            string id = ReadInstanceArgument(args);
            if (!IsValidId(id))
                throw new StartupException($"实例 ID '{id}' 不合法：只能包含字母、数字、短横线和下划线。");

            string root = GetInstanceRoot(id);
            if (!Directory.Exists(root))
            {
                if (string.Equals(id, "default", StringComparison.OrdinalIgnoreCase))
                {
                    CreateInstance("default", "默认实例", cloneFrom: null, avoidPorts: Array.Empty<int>(),
                        out _, out string error);
                    if (!string.IsNullOrEmpty(error))
                        throw new StartupException($"创建默认实例失败：{error}");
                    Note("已创建默认实例 instances/default。");
                }
                else
                {
                    string available = ListIds().Count > 0 ? string.Join(", ", ListIds()) : "（无）";
                    throw new StartupException($"实例 '{id}' 不存在。可用实例：{available}。");
                }
            }

            InstanceMetadata meta = LoadMeta(id);
            InstanceContext.Initialize(id, meta.Name, root);
            Note($"当前实例：{meta.Name}（{id}），目录 {root}");
        }

        public static string ReadInstanceArgument(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--instance", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    string value = args[i + 1].Trim();
                    if (value.Length > 0)
                        return value;
                }
            }
            return "default";
        }

        public static string DisplayName(string id) => string.Equals(id, "default", StringComparison.OrdinalIgnoreCase)
            ? "默认实例"
            : id;

        public static List<string> ListIds()
        {
            var ids = new List<string>();
            try
            {
                if (!Directory.Exists(InstancesRoot))
                    return ids;

                foreach (string directory in Directory.GetDirectories(InstancesRoot))
                {
                    string name = Path.GetFileName(directory);
                    if (name.StartsWith(".", StringComparison.Ordinal) || !IsValidId(name))
                        continue;
                    ids.Add(name);
                }
            }
            catch
            {
            }

            ids.Sort(StringComparer.OrdinalIgnoreCase);
            return ids;
        }

        public static InstanceMetadata LoadMeta(string id)
        {
            string path = GetMetaPath(id);
            try
            {
                if (File.Exists(path))
                {
                    InstanceMetadata? loaded = JsonSerializer.Deserialize<InstanceMetadata>(
                        File.ReadAllText(path), MetaReadOptions);
                    if (loaded != null)
                    {
                        loaded.Id = id;
                        loaded.Name = string.IsNullOrWhiteSpace(loaded.Name) ? DisplayName(id) : loaded.Name.Trim();
                        if (loaded.CreatedAtUtc == default)
                            loaded.CreatedAtUtc = Directory.GetCreationTimeUtc(GetInstanceRoot(id));
                        return loaded;
                    }
                }
            }
            catch
            {
            }

            return new InstanceMetadata
            {
                Id = id,
                Name = DisplayName(id),
                CreatedAtUtc = Directory.Exists(GetInstanceRoot(id))
                    ? Directory.GetCreationTimeUtc(GetInstanceRoot(id))
                    : DateTime.UtcNow
            };
        }

        public static bool SaveMeta(InstanceMetadata meta)
        {
            try
            {
                Directory.CreateDirectory(GetInstanceRoot(meta.Id));
                File.WriteAllText(GetMetaPath(meta.Id), JsonSerializer.Serialize(meta, MetaWriteOptions));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static InstanceRuntimeConfig LoadRuntimeConfig(string id)
        {
            string root = GetInstanceRoot(id);
            string path = Path.Combine(root, "config.json");
            if (!File.Exists(path))
            {
                return new InstanceRuntimeConfig
                {
                    Id = id,
                    Root = root,
                    GamePort = 24642,
                    RemotePort = 24647
                };
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                JsonElement rootElement = document.RootElement;

                int gamePort = ReadInt(rootElement, "Network", "Port", 24642);
                int remotePort = ReadInt(rootElement, "Remote", "Port", 24647);
                bool remoteEnabled = ReadBool(rootElement, "Remote", "Enabled", true);
                string bind = ReadString(rootElement, "Remote", "BindAddress", "127.0.0.1");
                string token = ReadString(rootElement, "Remote", "Token", "");

                return new InstanceRuntimeConfig
                {
                    Id = id,
                    Root = root,
                    GamePort = gamePort is >= 1024 and <= 65535 ? gamePort : 24642,
                    RemotePort = remotePort is >= 1024 and <= 65535 ? remotePort : 24647,
                    RemoteEnabled = remoteEnabled,
                    RemoteBindAddress = string.IsNullOrWhiteSpace(bind) ? "127.0.0.1" : bind.Trim(),
                    RemoteToken = token.Trim()
                };
            }
            catch
            {
                return new InstanceRuntimeConfig { Id = id, Root = root };
            }
        }

        /// <summary>Allocates a free (game UDP port, WebUI port) pair; remote = game + 5.</summary>
        public static (int GamePort, int RemotePort) AllocatePorts(IEnumerable<int> avoidPorts)
        {
            var used = new HashSet<int>();
            foreach (int port in avoidPorts)
            {
                if (port > 0)
                    used.Add(port);
            }

            foreach (string id in ListIds())
            {
                InstanceRuntimeConfig cfg = LoadRuntimeConfig(id);
                used.Add(cfg.GamePort);
                used.Add(cfg.RemotePort);
            }

            int game = 24642;
            int remote = game + 5;
            for (int attempt = 0; attempt < 4000 && game <= 65530; attempt++, game += 10, remote = game + 5)
            {
                if (used.Contains(game) || used.Contains(remote))
                    continue;
                if (game is < 1024 or > 65535 || remote is < 1024 or > 65535)
                    continue;
                return (game, remote);
            }

            return (24642, 24647);
        }

        public static bool CreateInstance(
            string id,
            string name,
            string? cloneFrom,
            IEnumerable<int> avoidPorts,
            out InstanceMetadata? metadata,
            out string error)
        {
            metadata = null;
            error = "";

            id = (id ?? "").Trim();
            name = (name ?? "").Trim();
            cloneFrom = string.IsNullOrWhiteSpace(cloneFrom) ? null : cloneFrom!.Trim();

            if (!IsValidId(id))
            {
                error = "实例 ID 不合法：只能包含字母、数字、短横线和下划线（最长 32 个字符）。";
                return false;
            }
            if (name.Length == 0)
                name = id;
            if (name.Length > 60)
                name = name[..60];

            lock (Sync)
            {
                string root = GetInstanceRoot(id);
                if (Directory.Exists(root))
                {
                    error = $"实例 '{id}' 已存在。";
                    return false;
                }

                string? cloneRoot = null;
                if (cloneFrom != null)
                {
                    if (!IsValidId(cloneFrom) || !Directory.Exists(GetInstanceRoot(cloneFrom)))
                    {
                        error = $"要复制的实例 '{cloneFrom}' 不存在。";
                        return false;
                    }
                    cloneRoot = GetInstanceRoot(cloneFrom);
                }

                try
                {
                    Directory.CreateDirectory(root);
                    foreach (string folder in new[] { "data", "mods", "plugins", "saves", "backups", "logs", "frp" })
                        Directory.CreateDirectory(Path.Combine(root, folder));

                    (int gamePort, int remotePort) = AllocatePorts(avoidPorts);
                    string configPath = Path.Combine(root, "config.json");

                    if (cloneRoot != null)
                    {
                        string[] entries =
                        {
                            "config.json", "data", "mods", "plugins", "saves", "backups", "rules", "ops.json", "muted.json"
                        };
                        foreach (string entry in entries)
                        {
                            string source = Path.Combine(cloneRoot, entry);
                            string target = Path.Combine(root, entry);
                            if (File.Exists(source))
                                File.Copy(source, target, overwrite: true);
                            else if (Directory.Exists(source))
                                CopyDirectory(source, target);
                        }
                    }

                    if (!File.Exists(configPath))
                    {
                        WriteDefaultConfig(configPath, gamePort, remotePort);
                    }
                    else
                    {
                        UpdateInstanceConfig(configPath, gamePort, remotePort, clone: true);
                    }

                    metadata = new InstanceMetadata
                    {
                        Id = id,
                        Name = name,
                        CreatedAtUtc = DateTime.UtcNow
                    };
                    SaveMeta(metadata);
                    return true;
                }
                catch (Exception ex)
                {
                    error = $"创建实例失败：{ex.Message}";
                    try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
                    metadata = null;
                    return false;
                }
            }
        }

        public static bool DeleteInstance(string id, out string error)
        {
            error = "";
            lock (Sync)
            {
                string root = GetInstanceRoot(id);
                if (!IsValidId(id) || !Directory.Exists(root))
                {
                    error = $"实例 '{id}' 不存在。";
                    return false;
                }

                try
                {
                    Directory.CreateDirectory(TrashRoot);
                    string target = Path.Combine(TrashRoot, $"{id}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
                    Directory.Move(root, target);
                    return true;
                }
                catch (Exception ex)
                {
                    error = $"删除实例失败：{ex.Message}";
                    return false;
                }
            }
        }

        public static void WriteRunPid()
        {
            try
            {
                Directory.CreateDirectory(InstanceContext.Root);
                File.WriteAllText(Path.Combine(InstanceContext.Root, "run.pid"), Environment.ProcessId.ToString());
            }
            catch
            {
            }
        }

        public static void RemoveRunPid()
        {
            try
            {
                string path = Path.Combine(InstanceContext.Root, "run.pid");
                if (!File.Exists(path))
                    return;
                string text = File.ReadAllText(path).Trim();
                if (int.TryParse(text, out int pid) && pid != Environment.ProcessId)
                    return;
                File.Delete(path);
            }
            catch
            {
            }
        }

        public static int ReadRunPid(string id)
        {
            try
            {
                string path = Path.Combine(GetInstanceRoot(id), "run.pid");
                if (!File.Exists(path))
                    return 0;
                return int.TryParse(File.ReadAllText(path).Trim(), out int pid) ? pid : 0;
            }
            catch
            {
                return 0;
            }
        }

        // ------------------------------------------------------------------ migration

        private static void MigrateLegacyIfNeeded()
        {
            string defaultRoot = Path.Combine(InstancesRoot, "default");
            if (Directory.Exists(defaultRoot))
                return;

            string shared = InstanceContext.SharedRoot;
            string[] fileEntries = { "config.json", "config.json.bak", "ops.json", "muted.json" };
            string[] directoryEntries =
            {
                "data", "mods", "plugins", "saves", "backups", "logs", "logs-test", "menu-chest-saves", "rules"
            };

            bool hasLegacy = fileEntries.Any(name => File.Exists(Path.Combine(shared, name))) ||
                             directoryEntries.Any(name => Directory.Exists(Path.Combine(shared, name)));
            if (!hasLegacy)
                return;

            try
            {
                Directory.CreateDirectory(defaultRoot);

                int moved = 0;
                foreach (string name in fileEntries.Concat(directoryEntries))
                {
                    string source = Path.Combine(shared, name);
                    string target = Path.Combine(defaultRoot, name);
                    if (!File.Exists(source) && !Directory.Exists(source))
                        continue;

                    try
                    {
                        if (File.Exists(source))
                        {
                            File.Move(source, target);
                        }
                        else
                        {
                            if (Directory.Exists(target) &&
                                !Directory.EnumerateFileSystemEntries(target).Any())
                            {
                                Directory.Delete(target);
                            }
                            Directory.Move(source, target);
                        }
                        moved++;
                    }
                    catch (Exception ex)
                    {
                        Note($"迁移 {name} 失败（可能正被占用）：{ex.Message}");
                    }
                }

                foreach (string folder in new[] { "data", "mods", "plugins", "saves", "backups", "logs", "frp" })
                    Directory.CreateDirectory(Path.Combine(defaultRoot, folder));

                FixLegacyConfigPaths(Path.Combine(defaultRoot, "config.json"), shared, defaultRoot);

                var meta = new InstanceMetadata
                {
                    Id = "default",
                    Name = "默认实例",
                    CreatedAtUtc = DateTime.UtcNow
                };
                SaveMeta(meta);
                Note($"已把原有单实例数据迁移到 instances/default（共 {moved} 项）。");
            }
            catch (Exception ex)
            {
                Note($"迁移旧数据到 instances/default 失败：{ex.Message}");
            }
        }

        private static void FixLegacyConfigPaths(string configPath, string oldRoot, string newRoot)
        {
            try
            {
                if (!File.Exists(configPath))
                    return;

                JsonNode? node = JsonNode.Parse(File.ReadAllText(configPath), documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (node is not JsonObject root)
                    return;

                bool changed = false;
                if (root["Paths"] is JsonObject paths)
                {
                    changed |= Relativize(paths, "SavesDirectory", oldRoot, newRoot);
                    changed |= Relativize(paths, "ContentPath", oldRoot, newRoot);
                }
                if (root["Frp"] is JsonObject frp)
                    changed |= Relativize(frp, "ConfigPath", oldRoot, newRoot);
                if (root["Plugins"] is JsonObject plugins)
                    changed |= Relativize(plugins, "Directory", oldRoot, newRoot);
                if (root["Smapi"] is JsonObject smapi)
                    changed |= Relativize(smapi, "Directory", oldRoot, newRoot);
                if (root["Logging"] is JsonObject logging)
                    changed |= Relativize(logging, "Directory", oldRoot, newRoot);
                if (root["Backup"] is JsonObject backup)
                    changed |= Relativize(backup, "Directory", oldRoot, newRoot);

                // Paths copied from another machine may point at a non-existent drive; fall back.
                if (root["Paths"] is JsonObject p)
                {
                    string saves = p["SavesDirectory"]?.GetValue<string>() ?? "";
                    if (Path.IsPathRooted(saves) && !Directory.Exists(Path.GetPathRoot(saves) ?? ""))
                    {
                        p["SavesDirectory"] = "saves";
                        changed = true;
                    }
                }

                if (changed)
                {
                    File.WriteAllText(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            catch
            {
            }
        }

        private static bool Relativize(JsonObject section, string key, string oldRoot, string newRoot)
        {
            string? value = section[key]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value))
                return false;

            string full = Path.GetFullPath(value);
            string oldFull = Path.GetFullPath(oldRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!full.StartsWith(oldFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            string relative = Path.GetRelativePath(oldFull, full).Replace('\\', '/');
            if (relative.StartsWith("..", StringComparison.Ordinal))
                return false;

            section[key] = relative;
            return true;
        }

        // ------------------------------------------------------------------ config helpers

        private static void WriteDefaultConfig(string configPath, int gamePort, int remotePort)
        {
            var config = new ServerConfig();
            config.Network.Port = gamePort;
            config.Paths.SavesDirectory = "saves";
            config.Remote.Enabled = true;
            config.Remote.BindAddress = "127.0.0.1";
            config.Remote.Port = remotePort;
            File.WriteAllText(configPath, JsonSerializer.Serialize(config, ConfigWriteOptions));
        }

        private static void UpdateInstanceConfig(string configPath, int gamePort, int remotePort, bool clone)
        {
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(File.ReadAllText(configPath), documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch
            {
                parsed = null;
            }

            if (parsed is not JsonObject root)
            {
                WriteDefaultConfig(configPath, gamePort, remotePort);
                return;
            }

            if (root["Network"] is not JsonObject network)
            {
                network = new JsonObject();
                root["Network"] = network;
            }
            network["Port"] = gamePort;

            if (root["Remote"] is not JsonObject remote)
            {
                remote = new JsonObject();
                root["Remote"] = remote;
            }
            remote["Port"] = remotePort;

            if (root["Paths"] is JsonObject paths)
            {
                string saves = paths["SavesDirectory"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(saves) || Path.IsPathRooted(saves))
                    paths["SavesDirectory"] = "saves";
                if (clone)
                    paths["NextWorldSave"] = "";
            }

            File.WriteAllText(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        // ------------------------------------------------------------------ json readers

        private static JsonElement? ReadSection(JsonElement root, string section)
        {
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (string.Equals(property.Name, section, StringComparison.OrdinalIgnoreCase))
                    return property.Value;
            }
            return null;
        }

        private static JsonElement? ReadProperty(JsonElement root, string section, string name)
        {
            JsonElement? sectionElement = ReadSection(root, section);
            if (sectionElement is not JsonElement value || value.ValueKind != JsonValueKind.Object)
                return null;
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value;
            }
            return null;
        }

        private static int ReadInt(JsonElement root, string section, string name, int fallback)
        {
            JsonElement? value = ReadProperty(root, section, name);
            if (value is JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int number))
                    return number;
                if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out int parsed))
                    return parsed;
            }
            return fallback;
        }

        private static bool ReadBool(JsonElement root, string section, string name, bool fallback)
        {
            JsonElement? value = ReadProperty(root, section, name);
            if (value is JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.True)
                    return true;
                if (element.ValueKind == JsonValueKind.False)
                    return false;
            }
            return fallback;
        }

        private static string ReadString(JsonElement root, string section, string name, string fallback)
        {
            JsonElement? value = ReadProperty(root, section, name);
            if (value is JsonElement element && element.ValueKind == JsonValueKind.String)
                return element.GetString() ?? fallback;
            return fallback;
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            foreach (string directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }
}
