#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using ValleyRain.Smapi;

namespace ValleyRain
{
    internal static partial class PanelOfflineApi
    {
        private sealed class OfflineModInfo
        {
            public string Id { get; init; } = "";
            public string Name { get; init; } = "";
            public string Author { get; init; } = "";
            public string Description { get; init; } = "";
            public string Version { get; init; } = "";
            public string Folder { get; init; } = "";
            public string DirectoryPath { get; init; } = "";
            public string EntryDll { get; init; } = "";
            public string Error { get; init; } = "";
            public bool Disabled { get; init; }
            public bool IsContentPack { get; init; }
            public string ConfigPath { get; init; } = "";
            public bool HasConfig { get; init; }
            public List<OfflineModDependency> Dependencies { get; init; } = new();

            public string Status => Error.Length > 0 ? "Failed" : Disabled ? "Disabled" : "Stopped";
        }

        private sealed class OfflineModDependency
        {
            public string UniqueId { get; init; } = "";
            public string MinimumVersion { get; init; } = "";
            public bool Required { get; init; } = true;
            public string ProviderVersion { get; init; } = "";
            public bool Satisfied { get; init; }
            public string Problem { get; init; } = "";
        }

        private sealed class OfflinePluginEntry
        {
            public string Name { get; init; } = "";
            public string Version { get; init; } = "";
            public string Package { get; init; } = "";
            public string FileName { get; init; } = "";
            public string Author { get; init; } = "";
            public string Description { get; init; } = "";
            public string SourcePath { get; init; } = "";
            public string DataPath { get; init; } = "";
            public string Status { get; init; } = "Stopped";
            public string Error { get; init; } = "";
            public bool IsBundle { get; init; }
            public bool IsDirectory { get; init; }
            public bool ManifestDisabled { get; init; }
            public string[] Permissions { get; init; } = Array.Empty<string>();
            public string UpdateUrl { get; init; } = "";
            public bool HasConfig { get; init; }
            public bool HasConfigSchema { get; init; }
            public PluginManifest Manifest { get; init; } = new();
        }

        private static bool HandleModsPluginsOffline(
            HttpListenerContext context, string id, string path, bool isPost, string query)
        {
            if (path.StartsWith("/api/mods", StringComparison.OrdinalIgnoreCase))
            {
                HandleModsOffline(context, id, path, isPost, query);
                return true;
            }
            if (path.StartsWith("/api/plugins", StringComparison.OrdinalIgnoreCase))
            {
                HandlePluginsOffline(context, id, path, isPost, query);
                return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ mods

        private static string ResolveModsRoot(string id) =>
            WithInstance(id, () => ServerConfig.Current.Smapi.ResolveModsRoot());

        private static List<OfflineModInfo> ScanMods(string id)
        {
            return WithInstance(id, () =>
            {
                string root = ServerConfig.Current.Smapi.ResolveModsRoot();
                var raw = new List<(string Dir, string Folder, JsonElement Manifest, string Error)>();
                var providers = new Dictionary<string, (string Version, bool Disabled)>(StringComparer.OrdinalIgnoreCase);

                if (!Directory.Exists(root))
                    return new List<OfflineModInfo>();

                foreach (string directory in Directory.GetDirectories(root))
                {
                    string folder = Path.GetFileName(directory);
                    if (folder.Equals(".trash", StringComparison.OrdinalIgnoreCase) ||
                        folder.Equals(".incoming", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string manifestPath = Path.Combine(directory, "manifest.json");
                    if (!File.Exists(manifestPath))
                        continue;

                    try
                    {
                        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath), new JsonDocumentOptions
                        {
                            CommentHandling = JsonCommentHandling.Skip,
                            AllowTrailingCommas = true
                        });
                        JsonElement manifest = document.RootElement.Clone();
                        raw.Add((directory, folder, manifest, ""));
                        string uniqueId = ReadManifestString(manifest, "UniqueID");
                        string version = ReadManifestString(manifest, "Version");
                        if (uniqueId.Length > 0)
                            providers[uniqueId] = (version, folder.StartsWith(".", StringComparison.Ordinal));
                    }
                    catch (Exception ex)
                    {
                        raw.Add((directory, folder, default, ex.Message));
                    }
                }

                var infos = new List<OfflineModInfo>();
                foreach (var item in raw)
                {
                    bool disabled = item.Folder.StartsWith(".", StringComparison.Ordinal);
                    string idValue = item.Error.Length > 0 ? item.Folder : ReadManifestString(item.Manifest, "UniqueID");
                    if (idValue.Length == 0)
                        idValue = item.Folder;
                    string name = item.Error.Length > 0 ? item.Folder : ReadManifestString(item.Manifest, "Name");
                    if (name.Length == 0)
                        name = item.Folder;

                    var deps = new List<OfflineModDependency>();
                    if (item.Error.Length == 0 && TryGetProperty(item.Manifest, "Dependencies", out JsonElement depArray) &&
                        depArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement dep in depArray.EnumerateArray())
                        {
                            string unique = ReadManifestString(dep, "UniqueID");
                            if (unique.Length == 0)
                                continue;
                            string minimum = ReadManifestString(dep, "MinimumVersion");
                            bool required = !TryGetProperty(dep, "IsRequired", out JsonElement req) ||
                                            req.ValueKind != JsonValueKind.False;
                            bool found = providers.TryGetValue(unique, out var provider);
                            bool satisfied = found && !provider.Disabled &&
                                             (minimum.Length == 0 || PluginVersion.Compare(provider.Version, minimum) >= 0);
                            string problem = satisfied ? ""
                                : !found ? "未安装"
                                : provider.Disabled ? "提供方已禁用"
                                : $"版本过低（需要 {minimum}，当前 {provider.Version}）";
                            deps.Add(new OfflineModDependency
                            {
                                UniqueId = unique,
                                MinimumVersion = minimum,
                                Required = required,
                                ProviderVersion = found ? provider.Version : "",
                                Satisfied = satisfied,
                                Problem = problem
                            });
                        }
                    }

                    string configPath = Path.Combine(item.Dir, "config.json");
                    infos.Add(new OfflineModInfo
                    {
                        Id = idValue,
                        Name = name,
                        Author = item.Error.Length > 0 ? "" : ReadManifestString(item.Manifest, "Author"),
                        Description = item.Error.Length > 0 ? "" : ReadManifestString(item.Manifest, "Description"),
                        Version = item.Error.Length > 0 ? "" : ReadManifestString(item.Manifest, "Version"),
                        Folder = item.Folder,
                        DirectoryPath = item.Dir,
                        EntryDll = item.Error.Length > 0 ? "" : ReadManifestString(item.Manifest, "EntryDll"),
                        Error = item.Error,
                        Disabled = disabled,
                        IsContentPack = item.Error.Length == 0 && TryGetProperty(item.Manifest, "ContentPackFor", out _),
                        ConfigPath = configPath,
                        HasConfig = File.Exists(configPath),
                        Dependencies = deps
                    });
                }

                return infos.OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase).ToList();
            });
        }

        private static OfflineModInfo? FindMod(string id, string idOrFolder)
        {
            if (string.IsNullOrWhiteSpace(idOrFolder))
                return null;
            return ScanMods(id).FirstOrDefault(mod =>
                string.Equals(mod.Folder, idOrFolder, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mod.Id, idOrFolder, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mod.Name, idOrFolder, StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in obj.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }
            value = default;
            return false;
        }

        private static string ReadManifestString(JsonElement obj, string name)
        {
            if (!TryGetProperty(obj, name, out JsonElement value))
                return "";
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
                _ => ""
            };
        }

        private static object BuildModsPayload(string id)
        {
            return WithInstance(id, () =>
            {
                ServerConfig config = ServerConfig.Current;
                string root = config.Smapi.ResolveModsRoot();
                List<OfflineModInfo> mods = ScanMods(id);
                int disabled = mods.Count(mod => mod.Disabled);
                int failed = mods.Count(mod => mod.Error.Length > 0);

                return new
                {
                    ok = true,
                    offline = true,
                    enabled = config.Smapi.Enabled,
                    started = false,
                    root,
                    uptimeSeconds = 0L,
                    totals = new
                    {
                        total = mods.Count,
                        loaded = 0,
                        disabled,
                        failed,
                        contentPacks = mods.Count(mod => mod.IsContentPack),
                        commands = 0,
                        updates = 0
                    },
                    market = new
                    {
                        enabled = config.ModMarket.Enabled,
                        busy = false,
                        nexusConfigured = !string.IsNullOrWhiteSpace(config.ModMarket.NexusApiKey),
                        curseForgeConfigured = !string.IsNullOrWhiteSpace(config.ModMarket.CurseForgeApiKey),
                        nexusBuiltIn = false,
                        curseForgeBuiltIn = false,
                        updateCheckHours = config.ModMarket.UpdateCheckHours,
                        lastCheckSummary = "服务端未启动（离线模式）",
                        restartPending = false,
                        catalog = "离线模式",
                        catalogCount = 0,
                        catalogSyncing = false,
                        nexusCatalog = "离线模式",
                        nexusCatalogCount = 0,
                        nexusCatalogSyncing = false
                    },
                    events = new
                    {
                        ticks = 0L,
                        seconds = 0L,
                        gameLaunched = 0,
                        saveLoaded = 0,
                        dayStarted = 0,
                        timeChanged = 0,
                        dayEnding = 0,
                        saving = 0,
                        saved = 0,
                        peerConnected = 0,
                        peerDisconnected = 0,
                        warped = 0,
                        inventoryChanged = 0,
                        levelChanged = 0
                    },
                    mods = mods.Select(mod => new
                    {
                        id = mod.Id,
                        name = mod.Name,
                        version = mod.Version,
                        author = mod.Author,
                        description = mod.Description,
                        folder = mod.Folder,
                        directoryPath = mod.DirectoryPath,
                        entryDll = mod.EntryDll,
                        status = mod.Status,
                        error = mod.Error,
                        commands = Array.Empty<string>(),
                        hasConfig = mod.HasConfig,
                        configPath = mod.ConfigPath,
                        market = (object?)null,
                        latestVersion = "",
                        updateAvailable = false,
                        dependencies = mod.Dependencies.Select(dep => new
                        {
                            id = dep.UniqueId,
                            minimumVersion = dep.MinimumVersion,
                            required = dep.Required,
                            providerVersion = dep.ProviderVersion,
                            satisfied = dep.Satisfied,
                            problem = dep.Problem
                        }).ToArray()
                    }).ToArray()
                };
            });
        }

        private static void HandleModsOffline(
            HttpListenerContext context, string id, string path, bool isPost, string query)
        {
            switch (path)
            {
                case "/api/mods":
                    PanelHost.WriteJson(context.Response, 200, BuildModsPayload(id));
                    return;

                case "/api/mods/config":
                    if (isPost) HandleModConfigSetOffline(context, id);
                    else HandleModConfigGetOffline(context, id, query);
                    return;

                case "/api/mods/market/status":
                    PanelHost.WriteJson(context.Response, 200, BuildMarketStatusOffline(id));
                    return;

                case "/api/mods/market/search":
                {
                    int page = (int)Math.Clamp(ParseLong(GetQueryValue(query, "page"), 1), 1, 9999);
                    int pageSize = (int)Math.Clamp(ParseLong(GetQueryValue(query, "pageSize"), 12), 1, 50);
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        error = "服务端未启动，mod 市场搜索需在启动实例后使用。",
                        results = Array.Empty<object>(),
                        errors = new[] { "服务端未启动，mod 市场搜索需在启动实例后使用。" },
                        page,
                        pageSize,
                        total = 0,
                        sort = "popular",
                        only = "all",
                        hasMore = false,
                        restartPending = false
                    });
                    return;
                }

                case "/api/mods/market/nexus/browser":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        available = false,
                        message = "服务端未启动，Nexus 内置浏览器由服务端进程托管，请先启动实例。"
                    });
                    return;

                case "/api/mods/market/install":
                case "/api/mods/market/install-nxm":
                case "/api/mods/market/install-url":
                case "/api/mods/market/update":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        message = "服务端未启动，请先启动实例再安装或更新 mod。"
                    });
                    return;

                case "/api/mods/market/sync":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        message = "服务端未启动，启动实例后再同步 mod 目录。"
                    });
                    return;

                case "/api/mods/market/config":
                    if (isPost) HandleMarketConfigSetOffline(context, id);
                    else HandleMarketConfigGetOffline(context, id);
                    return;

                case "/api/mods/market/disable":
                    HandleModDisableOffline(context, id, enable: false);
                    return;

                case "/api/mods/market/enable":
                    HandleModDisableOffline(context, id, enable: true);
                    return;

                case "/api/mods/market/remove":
                    HandleModRemoveOffline(context, id);
                    return;

                case "/api/mods/trash":
                    if (isPost) HandleModTrashActionOffline(context, id);
                    else HandleModTrashListOffline(context, id);
                    return;

                default:
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        error = "服务端未启动，该 mod 功能需要启动实例后使用。",
                        offline = true
                    });
                    return;
            }
        }

        private static void HandleModConfigGetOffline(HttpListenerContext context, string id, string query)
        {
            string folder = GetQueryValue(query, "folder");
            OfflineModInfo? mod = FindMod(id, folder);
            if (mod == null)
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = "找不到 mod" });
                return;
            }

            string modPath = Path.Combine(mod.DirectoryPath, "config.json");
            bool exists = File.Exists(modPath);
            string json = "";
            try
            {
                if (exists)
                    json = File.ReadAllText(modPath);
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
                return;
            }

            PanelHost.WriteJson(context.Response, 200, new
            {
                ok = true,
                name = mod.Name,
                folder = mod.Folder,
                path = modPath,
                exists,
                json = exists ? json : "{\n  \n}",
                offline = true
            });
        }

        private static void HandleModConfigSetOffline(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string folder = GetString(body, "folder");
            string json = GetString(body, "json");
            OfflineModInfo? mod = FindMod(id, folder);
            if (mod == null)
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = "找不到 mod" });
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "配置内容不能为空" });
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = $"JSON 格式错误：{ex.Message}" });
                return;
            }

            try
            {
                lock (PanelHost.InstanceLock(id))
                {
                    string path = Path.Combine(mod.DirectoryPath, "config.json");
                    string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, json);
                        if (File.Exists(path))
                            File.Replace(temp, path, null, ignoreMetadataErrors: true);
                        else
                            File.Move(temp, path);
                    }
                    finally
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    }
                }

                PanelHost.WriteJson(context.Response, 200, new
                {
                    ok = true,
                    message = "配置已保存，启动服务端后生效",
                    offline = true
                });
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
            }
        }

        private static object BuildMarketStatusOffline(string id)
        {
            return WithInstance(id, () =>
            {
                ServerConfig.ModMarketSection config = ServerConfig.Current.ModMarket;
                string root = ServerConfig.Current.Smapi.ResolveModsRoot();
                return new
                {
                    ok = true,
                    offline = true,
                    enabled = config.Enabled,
                    busy = false,
                    stage = "离线模式",
                    percent = 0,
                    message = "服务端未启动，目录同步与安装需启动实例后使用。",
                    root,
                    restartPending = false,
                    sources = new
                    {
                        nexus = !string.IsNullOrWhiteSpace(config.NexusApiKey),
                        curseForge = !string.IsNullOrWhiteSpace(config.CurseForgeApiKey),
                        nexusBuiltIn = false,
                        curseForgeBuiltIn = false
                    },
                    updateCheckHours = config.UpdateCheckHours,
                    lastCheckUtc = (DateTime?)null,
                    lastCheckSummary = "服务端未启动",
                    catalog = new
                    {
                        count = 0,
                        syncing = false,
                        percent = 0,
                        syncedAtUtc = (DateTime?)null,
                        error = "",
                        pending = false,
                        autoSyncHours = 0,
                        summary = "离线模式",
                        line = config.CatalogSource,
                        source = "offline",
                        sourceUrl = "",
                        githubUrl = config.CatalogGithubUrl,
                        giteeUrl = config.CatalogGiteeUrl,
                        giteeConfigured = !string.IsNullOrWhiteSpace(config.CatalogGiteeUrl),
                        nexus = new
                        {
                            count = 0,
                            syncing = false,
                            percent = 0,
                            syncedAtUtc = (DateTime?)null,
                            error = "",
                            summary = "离线模式"
                        }
                    },
                    updates = Array.Empty<object>()
                };
            });
        }

        private static string MaskKeyOffline(string key)
        {
            string text = (key ?? "").Trim();
            return text.Length <= 4 ? "••••" : "••••" + text[^4..];
        }

        private static void HandleMarketConfigGetOffline(HttpListenerContext context, string id)
        {
            PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
            {
                ServerConfig.ModMarketSection config = ServerConfig.Current.ModMarket;
                return new
                {
                    ok = true,
                    enabled = config.Enabled,
                    nexusConfigured = !string.IsNullOrWhiteSpace(config.NexusApiKey),
                    curseForgeConfigured = !string.IsNullOrWhiteSpace(config.CurseForgeApiKey),
                    nexusBuiltIn = false,
                    curseForgeBuiltIn = false,
                    nexusKeyHint = MaskKeyOffline(config.NexusApiKey),
                    curseForgeKeyHint = MaskKeyOffline(config.CurseForgeApiKey),
                    updateCheckHours = config.UpdateCheckHours,
                    offline = true
                };
            }));
        }

        private static void HandleMarketConfigSetOffline(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            PanelHost.WriteJson(context.Response, 200, WithInstance<object>(id, () =>
            {
                ServerConfig.ModMarketSection config = ServerConfig.Current.ModMarket;
                string nexus = GetString(body, "nexusApiKey").Trim();
                string curse = GetString(body, "curseForgeApiKey").Trim();
                int hours = GetInt(body, "updateCheckHours");
                if (nexus.Length > 0) config.NexusApiKey = nexus;
                if (curse.Length > 0) config.CurseForgeApiKey = curse;
                if (hours >= 0 && hours <= 168)
                    config.UpdateCheckHours = hours;
                ConfigLoader.MarkEdited("ModMarket.NexusApiKey");
                ConfigLoader.MarkEdited("ModMarket.CurseForgeApiKey");
                bool saved = ConfigLoader.Save();
                if (saved)
                    return new { ok = true, message = "市场配置已保存，启动服务端后生效。" };
                return new { ok = false, error = "写入配置失败" };
            }));
        }

        private static void HandleModDisableOffline(HttpListenerContext context, string id, bool enable)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string modId = GetString(body, "id");
            OfflineModInfo? mod = FindMod(id, modId);
            if (mod == null)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"没有找到 mod '{modId}'。" });
                return;
            }

            PanelHost.WriteJson(context.Response, 200, WithInstance<object>(id, () =>
            {
                try
                {
                    ServerConfig config = ServerConfig.Current;
                    string root = config.Smapi.ResolveModsRoot();
                    string trashName = string.IsNullOrWhiteSpace(config.ModMarket.TrashDirectory)
                        ? ".trash"
                        : config.ModMarket.TrashDirectory;
                    if (!enable)
                    {
                        if (mod.Folder.StartsWith(".", StringComparison.Ordinal))
                            return new { ok = true, message = $"{mod.Name} 已经是禁用状态。", restartPending = false };
                        string relative = SmapiModTrash.Move(root, trashName, mod.DirectoryPath, "disabled", mod.Name, mod.Id, null);
                        return new
                        {
                            ok = true,
                            message = $"{mod.Name} 已移入回收站（{relative}）；启动服务端后不再加载，可在「回收站」里还原。",
                            restartPending = true
                        };
                    }

                    if (SmapiModTrash.Restore(root, trashName, modId, out string restored))
                        return new { ok = true, message = restored, restartPending = true };

                    if (mod.Folder.StartsWith(".", StringComparison.Ordinal))
                    {
                        string source = Path.Combine(root, mod.Folder);
                        string target = Path.Combine(root, mod.Folder.TrimStart('.'));
                        if (Directory.Exists(target))
                            return new { ok = false, message = $"目标目录已存在：{Path.GetFileName(target)}" };
                        Directory.Move(source, target);
                        return new { ok = true, message = $"{mod.Name} 已启用；启动服务端后生效。", restartPending = true };
                    }
                    return new { ok = false, message = $"{mod.Name} 已经是启用状态。" };
                }
                catch (Exception ex)
                {
                    return new { ok = false, message = ex.Message };
                }
            }));
        }

        private static void HandleModRemoveOffline(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string modId = GetString(body, "id");
            OfflineModInfo? mod = FindMod(id, modId);
            if (mod == null)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"没有找到 mod '{modId}'。" });
                return;
            }

            try
            {
                PanelHost.WriteJson(context.Response, 200, WithInstance<object>(id, () =>
                {
                    string root = Path.GetFullPath(ServerConfig.Current.Smapi.ResolveModsRoot());
                    string rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                        Path.DirectorySeparatorChar;
                    string target = Path.GetFullPath(mod.DirectoryPath);
                    if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(target))
                        return new { ok = false, message = $"mod 目录无效或不存在，已取消删除：{mod.Folder}" };

                    Directory.Delete(target, recursive: true);
                    return new
                    {
                        ok = true,
                        message = $"已永久删除 '{mod.Name}'（mods/{mod.Folder}）。",
                        offline = true
                    };
                }));
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"删除失败：{ex.Message}" });
            }
        }

        private static string ResolveTrashName(string id) =>
            WithInstance(id, () =>
            {
                string value = ServerConfig.Current.ModMarket.TrashDirectory;
                return string.IsNullOrWhiteSpace(value) ? ".trash" : value.Trim();
            });

        private static void HandleModTrashListOffline(HttpListenerContext context, string id)
        {
            string root = ResolveModsRoot(id);
            string trashName = ResolveTrashName(id);
            IReadOnlyList<SmapiTrashEntry> entries = string.IsNullOrWhiteSpace(root)
                ? Array.Empty<SmapiTrashEntry>()
                : SmapiModTrash.List(root, trashName);
            long totalBytes = entries.Sum(entry => entry.SizeBytes);

            PanelHost.WriteJson(context.Response, 200, new
            {
                ok = true,
                folder = trashName,
                count = entries.Count,
                totalBytes,
                totalText = FormatBytes(totalBytes),
                entries = entries.Select(entry => new
                {
                    folder = entry.Folder,
                    name = entry.Name,
                    originalFolder = entry.OriginalFolder,
                    modId = entry.ModId,
                    source = entry.Source,
                    reason = entry.Reason,
                    trashedAtUtc = entry.TrashedAtUtc.ToString("o"),
                    sizeBytes = entry.SizeBytes,
                    sizeText = FormatBytes(entry.SizeBytes)
                }).ToArray()
            });
        }

        private static void HandleModTrashActionOffline(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string folder = GetString(body, "folder");
            string root = ResolveModsRoot(id);
            string trashName = ResolveTrashName(id);

            if (string.IsNullOrWhiteSpace(root))
            {
                PanelHost.WriteJson(context.Response, 400, new { ok = false, message = "SMAPI mod 目录未就绪。" });
                return;
            }

            lock (PanelHost.InstanceLock(id))
            {
                switch (action)
                {
                    case "restore":
                    {
                        bool ok = SmapiModTrash.Restore(root, trashName, folder, out string message);
                        PanelHost.WriteJson(context.Response, ok ? 200 : 400, new { ok, message });
                        return;
                    }
                    case "delete":
                    {
                        bool ok = SmapiModTrash.Delete(root, trashName, folder, out string message);
                        PanelHost.WriteJson(context.Response, ok ? 200 : 400, new { ok, message });
                        return;
                    }
                    case "clear":
                    {
                        bool ok = SmapiModTrash.Clear(root, trashName, out string message, out int removed, out long freed);
                        PanelHost.WriteJson(context.Response, ok ? 200 : 400, new
                        {
                            ok,
                            message,
                            removed,
                            freedBytes = freed
                        });
                        return;
                    }
                    default:
                        PanelHost.WriteJson(context.Response, 400, new { ok = false, message = $"未知操作 '{action}'。" });
                        return;
                }
            }
        }

        // ------------------------------------------------------------------ plugins

        private static List<OfflinePluginEntry> ScanPlugins(string id)
        {
            return WithInstance(id, () =>
            {
                ServerConfig config = ServerConfig.Current;
                string root = config.Plugins.ResolvePluginsRoot();
                var entries = new List<OfflinePluginEntry>();
                if (!Directory.Exists(root))
                    return entries;

                var packages = new List<string>();
                try
                {
                    packages.AddRange(Directory.GetFiles(root, "*" + PluginPackage.Extension, SearchOption.TopDirectoryOnly));
                    if (config.Plugins.DevelopmentMode)
                    {
                        foreach (string folder in Directory.GetDirectories(root))
                        {
                            if (!PluginPackage.IsDevelopmentPackage(folder))
                                continue;
                            string devStem = Path.GetFileName(folder);
                            packages.RemoveAll(item =>
                                string.Equals(Path.GetFileNameWithoutExtension(item), devStem, StringComparison.OrdinalIgnoreCase));
                            packages.Add(folder);
                        }
                    }
                    packages.Sort(StringComparer.OrdinalIgnoreCase);
                }
                catch
                {
                    return entries;
                }

                foreach (string packagePath in packages)
                {
                    bool isDirectory = Directory.Exists(packagePath);
                    string fileName = Path.GetFileName(packagePath);
                    string stem = Path.GetFileNameWithoutExtension(packagePath);
                    if (isDirectory)
                        stem = Path.GetFileName(packagePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? stem;

                    PluginManifest manifest = isDirectory
                        ? PluginManifest.Load(packagePath, stem)
                        : PluginPackage.ReadManifest(packagePath, stem);

                    string marker = isDirectory ? Path.Combine(packagePath, ".disabled") : packagePath + ".disabled";
                    bool packageDisabled = File.Exists(marker) ||
                                           config.Plugins.IsDisabled(stem) ||
                                           config.Plugins.IsDisabled(fileName);

                    var list = new List<(PluginManifest Manifest, string Name, bool ManifestDisabled)>();
                    if (manifest.IsBundle)
                    {
                        foreach (PluginManifest.PluginEntry entry in manifest.Plugins)
                        {
                            PluginManifest effective = manifest.ForEntry(entry);
                            list.Add((effective, effective.Name, !entry.Enabled));
                        }
                    }
                    else
                    {
                        list.Add((manifest, string.IsNullOrWhiteSpace(manifest.Name) ? stem : manifest.Name, false));
                    }

                    string dataBase = Path.Combine(root, stem);
                    foreach (var item in list)
                    {
                        string dataPath = manifest.IsBundle
                            ? Path.Combine(dataBase, PluginPackage.SanitizeFolderName(item.Name))
                            : dataBase;
                        bool disabled = packageDisabled || item.ManifestDisabled ||
                                        config.Plugins.IsDisabled(item.Name);
                        string configPath = Path.Combine(dataPath, "config.json");
                        entries.Add(new OfflinePluginEntry
                        {
                            Name = item.Name,
                            Version = item.Manifest.Version ?? "",
                            Package = stem,
                            FileName = fileName,
                            Author = item.Manifest.Author ?? "",
                            Description = item.Manifest.Description ?? "",
                            SourcePath = packagePath,
                            DataPath = dataPath,
                            Status = disabled ? "Disabled" : "Stopped",
                            Error = "",
                            IsBundle = manifest.IsBundle,
                            IsDirectory = isDirectory,
                            ManifestDisabled = item.ManifestDisabled,
                            Permissions = item.Manifest.Permissions?.ToArray() ?? Array.Empty<string>(),
                            UpdateUrl = item.Manifest.UpdateUrl ?? "",
                            HasConfig = File.Exists(configPath),
                            HasConfigSchema = item.Manifest.ConfigSchema.Count > 0,
                            Manifest = item.Manifest
                        });
                    }
                }

                return entries;
            });
        }

        private static OfflinePluginEntry? FindPlugin(string id, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            return ScanPlugins(id).FirstOrDefault(plugin =>
                string.Equals(plugin.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(plugin.Package, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(plugin.FileName, name, StringComparison.OrdinalIgnoreCase));
        }

        private static void HandlePluginsOffline(
            HttpListenerContext context, string id, string path, bool isPost, string query)
        {
            switch (path)
            {
                case "/api/plugins":
                {
                    List<OfflinePluginEntry> plugins = ScanPlugins(id);
                    string root = WithInstance(id, () => ServerConfig.Current.Plugins.ResolvePluginsRoot());
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        offline = true,
                        root,
                        totals = new
                        {
                            total = plugins.Count,
                            loaded = 0,
                            disabled = plugins.Count(item => item.Status == "Disabled"),
                            failed = plugins.Count(item => item.Status == "Failed")
                        },
                        plugins = plugins.Select(plugin => new
                        {
                            name = plugin.Name,
                            version = plugin.Version,
                            package = plugin.Package,
                            author = plugin.Author,
                            description = plugin.Description,
                            sourcePath = plugin.SourcePath,
                            dataPath = plugin.DataPath,
                            status = plugin.Status,
                            error = plugin.Error,
                            isBundle = plugin.IsBundle,
                            permissions = plugin.Permissions,
                            updateUrl = plugin.UpdateUrl,
                            commands = Array.Empty<string>(),
                            hasConfig = plugin.HasConfig,
                            hasConfigSchema = plugin.HasConfigSchema,
                            webUi = false
                        }).ToArray()
                    });
                    return;
                }

                case "/api/plugins/config":
                    if (isPost) HandlePluginConfigSetOffline(context, id);
                    else HandlePluginConfigGetOffline(context, id, query);
                    return;

                case "/api/plugins/action":
                    HandlePluginActionOffline(context, id);
                    return;

                case "/api/plugins/logs":
                    HandlePluginLogsOffline(context, id, query);
                    return;

                case "/api/plugins/upload":
                    HandlePluginUploadOffline(context, id);
                    return;

                case "/api/plugins/permissions":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        error = "服务端未启动，插件权限编辑需启动实例后使用。"
                    });
                    return;

                default:
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        error = "服务端未启动，该插件功能需要启动实例后使用。",
                        offline = true
                    });
                    return;
            }
        }

        private static void HandlePluginConfigGetOffline(HttpListenerContext context, string id, string query)
        {
            string name = GetQueryValue(query, "name");
            OfflinePluginEntry? plugin = FindPlugin(id, name);
            if (plugin == null)
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = "找不到插件" });
                return;
            }

            string filePath = Path.Combine(plugin.DataPath, "config.json");
            bool exists = File.Exists(filePath);
            string json = "";
            try
            {
                if (exists)
                    json = File.ReadAllText(filePath);
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
                return;
            }

            PanelHost.WriteJson(context.Response, 200, new
            {
                ok = true,
                name = plugin.Name,
                dataPath = plugin.DataPath,
                path = filePath,
                exists,
                permissions = plugin.Permissions,
                schema = plugin.Manifest.ConfigSchema.Select(field => new
                {
                    key = field.Key,
                    label = field.Label,
                    type = field.Type,
                    description = field.Description,
                    @default = field.Default,
                    group = field.Group,
                    placeholder = field.Placeholder,
                    secret = field.Secret,
                    multiline = field.Multiline,
                    required = field.Required,
                    min = field.Min,
                    max = field.Max,
                    choices = field.Choices
                }).ToArray(),
                json = exists ? json : "{\n  \n}",
                offline = true
            });
        }

        private static void HandlePluginConfigSetOffline(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name");
            string json = GetString(body, "json");
            OfflinePluginEntry? plugin = FindPlugin(id, name);
            if (plugin == null)
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = "找不到插件" });
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "配置内容不能为空" });
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = $"JSON 格式错误：{ex.Message}" });
                return;
            }

            try
            {
                lock (PanelHost.InstanceLock(id))
                {
                    Directory.CreateDirectory(plugin.DataPath);
                    string filePath = Path.Combine(plugin.DataPath, "config.json");
                    string temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllText(temp, json);
                        if (File.Exists(filePath))
                            File.Replace(temp, filePath, null, ignoreMetadataErrors: true);
                        else
                            File.Move(temp, filePath);
                    }
                    finally
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    }
                }

                PanelHost.WriteJson(context.Response, 200, new
                {
                    ok = true,
                    message = "配置已保存，启动服务端后生效",
                    offline = true
                });
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
            }
        }

        private static void HandlePluginActionOffline(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string name = GetString(body, "name").Trim();

            OfflinePluginEntry? plugin = FindPlugin(id, name);
            if (plugin == null)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"找不到插件 '{name}'。" });
                return;
            }

            switch (action)
            {
                case "reload":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        message = "服务端未启动，无需热重载；启动时会加载最新插件与配置。"
                    });
                    return;

                case "enable":
                case "disable":
                {
                    bool enable = action == "enable";
                    PanelHost.WriteJson(context.Response, 200, WithInstance<object>(id, () =>
                    {
                        ServerConfig config = ServerConfig.Current;
                        bool packageLevel = string.Equals(name, plugin.Package, StringComparison.OrdinalIgnoreCase) ||
                                            !plugin.IsBundle;
                        config.Plugins.Disabled.RemoveAll(item =>
                            enable && (string.Equals(item, name, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(item, plugin.Package, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(item, plugin.FileName, StringComparison.OrdinalIgnoreCase)));
                        if (!enable)
                        {
                            string disabledName = packageLevel ? plugin.Package : plugin.Name;
                            if (!config.Plugins.Disabled.Any(item => string.Equals(item, disabledName, StringComparison.OrdinalIgnoreCase)))
                                config.Plugins.Disabled.Add(disabledName);
                        }

                        if (enable)
                        {
                            string marker = plugin.IsDirectory
                                ? Path.Combine(plugin.SourcePath, ".disabled")
                                : plugin.SourcePath + ".disabled";
                            try { if (File.Exists(marker)) File.Delete(marker); } catch { }
                        }

                        bool saved = ConfigLoader.Save();
                        if (saved)
                        {
                            return new
                            {
                                ok = true,
                                message = $"已{(enable ? "启用" : "禁用")}插件 '{name}'，启动服务端后生效。",
                                offline = true
                            };
                        }
                        return new { ok = false, message = "写入配置失败。" };
                    }));
                    return;
                }

                case "delete":
                {
                    if (plugin.IsDirectory)
                    {
                        PanelHost.WriteJson(context.Response, 200, new
                        {
                            ok = false,
                            message = $"'{plugin.Package}' 是开发目录包，请手动删除 {plugin.SourcePath}。"
                        });
                        return;
                    }
                    try
                    {
                        if (File.Exists(plugin.SourcePath))
                            File.Delete(plugin.SourcePath);
                        if (File.Exists(plugin.SourcePath + ".disabled"))
                            File.Delete(plugin.SourcePath + ".disabled");
                        PanelHost.WriteJson(context.Response, 200, new
                        {
                            ok = true,
                            message = $"已删除插件包 '{plugin.Package}'（数据目录保留）",
                            offline = true
                        });
                    }
                    catch (Exception ex)
                    {
                        PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"删除失败：{ex.Message}" });
                    }
                    return;
                }

                case "install":
                case "update":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        message = "服务端未启动，请先启动实例再安装或更新插件。"
                    });
                    return;

                default:
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"未知操作：{action}" });
                    return;
            }
        }

        private static void HandlePluginLogsOffline(HttpListenerContext context, string id, string query)
        {
            string name = GetQueryValue(query, "name");
            if (name.Length == 0)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "缺少插件名" });
                return;
            }

            FileInfo? file = FindNewestLogFile(id);
            var lines = new List<string>();
            if (file != null)
            {
                string text = ReadTailText(file.FullName, 512 * 1024);
                foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
                {
                    if (line.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Plugin:" + name, StringComparison.OrdinalIgnoreCase))
                    {
                        lines.Add(line);
                    }
                }
                if (lines.Count > 500)
                    lines = lines.Skip(lines.Count - 500).ToList();
            }

            PanelHost.WriteJson(context.Response, 200, new { ok = true, name, lines, offline = true });
        }

        private static void HandlePluginUploadOffline(HttpListenerContext context, string id)
        {
            string rawName = context.Request.Headers["X-File-Name"] ?? GetQueryValueFromRequest(context.Request, "name") ?? "";
            string name = Path.GetFileName(Uri.UnescapeDataString(rawName)).Trim();
            string extension = Path.GetExtension(name).ToLowerInvariant();
            if (name.Length == 0 || (extension != ".vsp" && extension != ".zip"))
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "只接受 .vsp 或 .zip 插件包" });
                return;
            }

            string root = WithInstance(id, () => ServerConfig.Current.Plugins.ResolvePluginsRoot());
            Directory.CreateDirectory(root);
            string targetName = extension == ".zip" ? Path.ChangeExtension(name, ".vsp") : name;
            string targetPath = Path.Combine(root, targetName);
            string tempPath = targetPath + ".upload-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                long uploaded = HttpDownloader.CopyToFile(
                    context.Request.InputStream, tempPath, 256L * 1024 * 1024, "插件包超过 256MB");

                if (uploaded == 0)
                {
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "上传内容为空" });
                    return;
                }

                if (File.Exists(targetPath))
                    File.Delete(targetPath);
                File.Move(tempPath, targetPath);
                PanelHost.WriteJson(context.Response, 200, new
                {
                    ok = true,
                    name = targetName,
                    message = $"已上传插件包：{targetName}，启动服务端后生效。",
                    offline = true
                });
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"上传失败：{ex.Message}" });
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
    }
}
