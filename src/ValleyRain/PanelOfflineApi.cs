#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValleyRain
{
    /// <summary>
    /// Offline WebUI API used by the panel when an instance is stopped. File-based features
    /// (config, mods, plugins, logs, saves, backups, access, storage) work directly against the
    /// instance folder; game-only actions return a clear "start the instance" message.
    /// </summary>
    internal static partial class PanelOfflineApi
    {
        private static readonly Regex LogLinePattern = new(
            @"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3})\s+(?<level>[A-Za-z]+)\s+(?<cat>\S+)\s+(?<msg>.*)$",
            RegexOptions.Compiled);

        public static void Handle(HttpListenerContext context, string id, string apiPath, string query)
        {
            try
            {
                Dispatch(context, id, apiPath, query);
            }
            catch (Exception ex)
            {
                try
                {
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
                }
                catch
                {
                }
            }
        }

        private static readonly HashSet<string> OfflinePostOnlyPaths = new(StringComparer.OrdinalIgnoreCase)
        {
            "/api/config/import",
            "/api/config/reset",
            "/api/storage/cleanup",
            "/api/backups/create",
            "/api/backups/verify",
            "/api/backups/restore",
            "/api/backups/upload",
            "/api/frp/action",
            "/api/frp/sakura",
            "/api/frp/sakura/create",
            "/api/editor/open"
        };

        private static void Dispatch(HttpListenerContext context, string id, string path, string query)
        {
            bool isPost = string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);
            if (!isPost && OfflinePostOnlyPaths.Contains(path))
            {
                PanelHost.WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                return;
            }

            switch (path)
            {
                case "/api/ping":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        authRequired = false,
                        version = Banner.Version,
                        offline = true
                    });
                    return;

                case "/api/overview":
                    PanelHost.WriteJson(context.Response, 200, WithInstance(id, () => BuildOfflineOverview(id)));
                    return;

                case "/api/commands":
                    PanelHost.WriteJson(context.Response, 200, new { ok = true, commands = Array.Empty<object>(), offline = true });
                    return;

                case "/api/command":
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "服务端未启动，无法执行控制台命令。请先启动实例。" });
                    return;

                case "/api/server/action":
                    HandleServerAction(context, id);
                    return;

                case "/api/world/action":
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "服务端未启动，无法执行世界操作。请先启动实例。" });
                    return;

                case "/api/metrics/history":
                    PanelHost.WriteJson(context.Response, 200, new { ok = true, intervalSeconds = 10, samples = Array.Empty<object>() });
                    return;

                case "/api/logs":
                    HandleLogs(context, id, query);
                    return;

                case "/api/logs/files":
                    HandleLogFiles(context, id);
                    return;

                case "/api/logs/file":
                    HandleLogFile(context, id, query);
                    return;

                case "/api/logs/download":
                    HandleLogDownload(context, id, query);
                    return;

                case "/api/editor/open":
                    if (isPost) HandleEditorOpen(context, id);
                    else PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "method not allowed" });
                    return;

                case "/api/editor/files":
                    PanelHost.WriteJson(context.Response, 200, WithInstance(id, () => new
                    {
                        ok = true,
                        files = TextEditorLauncher.ListEditableFiles(InstanceContext.Root),
                        defaultPath = "config.json"
                    }));
                    return;

                case "/api/config":
                    if (isPost) HandleConfigSet(context, id);
                    else HandleConfigList(context, id);
                    return;

                case "/api/config/export":
                    PanelHost.WriteJson(context.Response, 200, WithInstance(id, () => new { ok = true, json = ConfigLoader.ExportJson() }));
                    return;

                case "/api/config/import":
                    HandleConfigImport(context, id);
                    return;

                case "/api/config/reset":
                    PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
                    {
                        bool ok = ConfigLoader.ResetToDefaults(out string message, configureLogging: false);
                        return new { ok, message };
                    }));
                    return;

                case "/api/storage":
                    PanelHost.WriteJson(context.Response, 200, BuildStorage(id));
                    return;

                case "/api/storage/cleanup":
                    HandleStorageCleanup(context, id);
                    return;

                case "/api/saves":
                    if (isPost) HandleSavesAction(context, id);
                    else HandleSavesList(context, id);
                    return;

                case "/api/access":
                    if (isPost) HandleAccessMutation(context, id);
                    else PanelHost.WriteJson(context.Response, 200, WithInstance(id, () => new { ok = true, access = SnapshotAccessOffline(id) }));
                    return;

                case "/api/access/mute":
                    HandleMute(context, id);
                    return;

                case "/api/backups":
                    HandleBackupList(context, id);
                    return;

                case "/api/backups/create":
                    HandleBackupCreate(context, id);
                    return;

                case "/api/backups/verify":
                    HandleBackupVerify(context, id);
                    return;

                case "/api/backups/restore":
                    HandleBackupRestore(context, id);
                    return;

                case "/api/backups/download":
                    HandleBackupDownload(context, id, query);
                    return;

                case "/api/backups/upload":
                    HandleBackupUpload(context, id);
                    return;

                case "/api/update":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        checking = false,
                        enabled = false,
                        repository = "",
                        result = (object?)null,
                        offline = true
                    });
                    return;

                case "/api/update/download":
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "服务端未启动，无法下载更新。" });
                    return;

                case "/api/frp":
                    PanelHost.WriteJson(context.Response, 200, WithInstance(id, BuildFrpOffline));
                    return;

                case "/api/frp/config":
                    PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
                    {
                        string path = FrpManager.ResolveConfigPath();
                        string text = "";
                        try
                        {
                            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                                text = File.ReadAllText(path);
                        }
                        catch
                        {
                        }
                        return new { ok = true, text };
                    }));
                    return;

                case "/api/frp/action":
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "服务端未启动，请先启动实例后再控制 FRP。" });
                    return;

                case "/api/frp/sakura":
                    HandleFrpSakuraSave(context, id);
                    return;

                case "/api/frp/sakura/panel":
                case "/api/frp/sakura/create":
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "服务端未启动，离线模式不查询樱花面板。" });
                    return;

                case "/api/plugins/web/panels":
                    PanelHost.WriteJson(context.Response, 200, new { ok = true, panels = Array.Empty<object>(), offline = true });
                    return;

                case "/api/plugins/web/action":
                case "/api/plugins/web/resource":
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "服务端未启动，插件面板不可用。" });
                    return;

                case "/api/plugins/repo":
                    PanelHost.WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        sources = 0,
                        plugins = Array.Empty<object>(),
                        errors = new[] { "服务端未启动，离线模式不查询插件仓库。" }
                    });
                    return;

                default:
                    if (HandleModsPluginsOffline(context, id, path, isPost, query))
                        return;
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "服务端未启动，该功能需要启动实例后使用。", offline = true });
                    return;
            }
        }

        // ------------------------------------------------------------------ instance scoping

        [ThreadStatic]
        private static string _scopeId = "";

        [ThreadStatic]
        private static int _scopeDepth;

        private static T WithInstance<T>(string id, Func<T> action)
        {
            // Nested helpers (e.g. BuildModsPayload -> ScanMods) reuse the active scope
            // instead of re-reading config.json for every internal call.
            if (_scopeDepth > 0 && string.Equals(_scopeId, id, StringComparison.OrdinalIgnoreCase))
                return action();

            // Per-instance lock instead of one global lock: requests for different instances
            // run in parallel, while lifecycle actions and mutations for one instance stay
            // serialized. Instance/config state itself is thread-scoped.
            lock (PanelHost.InstanceLock(id))
            {
                string previousScopeId = _scopeId;
                int previousDepth = _scopeDepth;
                bool previousSuppress = ServerSettings.SuppressSideEffects;
                bool configPushed = false;
                ServerConfig? previousConfig = null;
                InstanceContext.PushScope();
                try
                {
                    InstanceMetadata meta = InstanceStore.LoadMeta(id);
                    InstanceContext.Initialize(id, meta.Name, InstanceStore.GetInstanceRoot(id));
                    previousConfig = ServerConfig.PushScope(ConfigLoader.LoadForTools());
                    configPushed = true;
                    ServerSettings.SuppressSideEffects = true;
                    _scopeId = id;
                    _scopeDepth = previousDepth + 1;
                    return action();
                }
                finally
                {
                    _scopeId = previousScopeId;
                    _scopeDepth = previousDepth;
                    ServerSettings.SuppressSideEffects = previousSuppress;
                    if (configPushed)
                        ServerConfig.PopScope(previousConfig);
                    InstanceContext.PopScope();
                }
            }
        }

        private static void WithInstance(string id, Action action) =>
            WithInstance<object?>(id, () =>
            {
                action();
                return null;
            });

        // ------------------------------------------------------------------ overview / server

        private static object BuildOfflineOverview(string id)
        {
            ServerConfig config = ServerConfig.Current;
            string world = config.Paths.WorldSave ?? "";
            if (world.Equals(SaveSelection.NewWorldChoice, StringComparison.OrdinalIgnoreCase))
                world = "";

            return new
            {
                ok = true,
                offline = true,
                version = Banner.Version,
                world,
                calendar = "服务端未启动",
                year = 0,
                season = "",
                day = 0,
                timeOfDay = 0,
                playersOnline = 0,
                maxPlayers = config.World.MaxFarmhands,
                tickCount = 0,
                lastTickMs = 0.0,
                averageTickMs = 0.0,
                slowTickCount = 0,
                uptimeSeconds = 0L,
                timePaused = true,
                maintenance = new
                {
                    enabled = config.Maintenance.Enabled,
                    nextRestart = "",
                    warnMinutes = config.Maintenance.WarnMinutes
                },
                net = new
                {
                    sentKBps = 0.0,
                    recvKBps = 0.0,
                    packetsSent = 0L,
                    packetsReceived = 0L,
                    bytesSent = 0L,
                    bytesReceived = 0L
                },
                memory = new
                {
                    workingSetMB = 0.0,
                    gcHeapMB = 0.0,
                    threads = 0
                },
                frp = new
                {
                    enabled = config.Frp.Enabled,
                    state = "Stopped",
                    pid = 0,
                    loopback = true
                },
                players = Array.Empty<object>()
            };
        }

        private static void HandleServerAction(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            switch (action)
            {
                case "start":
                {
                    bool ok = PanelHost.TryStartInstance(id, out string error);
                    PanelHost.WriteJson(context.Response, 200, ok
                        ? new { ok = true, message = "正在启动实例，请稍候刷新。", offline = true }
                        : new { ok = false, error, offline = true });
                    return;
                }
                case "restart":
                {
                    bool ok = PanelHost.TryStartInstance(id, out string error);
                    PanelHost.WriteJson(context.Response, 200, ok
                        ? new { ok = true, message = "实例未运行，已开始启动。", offline = true }
                        : new { ok = false, error, offline = true });
                    return;
                }
                case "stop":
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "实例当前未在运行。", offline = true });
                    return;
                default:
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = $"未知操作：{action}" });
                    return;
            }
        }

        // ------------------------------------------------------------------ logs

        private static void HandleLogs(HttpListenerContext context, string id, string query)
        {
            long since = ParseLong(GetQueryValue(query, "since"));
            int limit = (int)Math.Clamp(ParseLong(GetQueryValue(query, "limit"), 300), 1, 1000);
            string levelText = GetQueryValue(query, "level");
            string category = GetQueryValue(query, "category");

            int minRank = string.IsNullOrWhiteSpace(levelText) || !Log.TryParseLevel(levelText, out LogLevel minimum)
                ? 0
                : LevelRank(minimum.ToString());

            FileInfo? file = FindNewestLogFile(id);
            if (file == null)
            {
                PanelHost.WriteJson(context.Response, 200, new
                {
                    ok = true,
                    file = "",
                    fileEnabled = false,
                    nextId = 0,
                    items = Array.Empty<object>()
                });
                return;
            }

            List<LogItem> parsed = GetParsedLog(id, file);
            int nextId = parsed.Count > 0 ? parsed[^1].Id : 0;
            List<LogItem> filtered = parsed
                .Where(item => item.Id > since &&
                               LevelRank(item.Level) >= minRank &&
                               (string.IsNullOrWhiteSpace(category) || item.Category.StartsWith(category, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (filtered.Count > limit)
                filtered = filtered.Skip(filtered.Count - limit).ToList();

            PanelHost.WriteJson(context.Response, 200, new
            {
                ok = true,
                file = file.Name,
                fileEnabled = true,
                nextId,
                items = filtered.Select(item => new
                {
                    id = item.Id,
                    time = item.Timestamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    timestamp = item.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    ts = new DateTimeOffset(item.Timestamp).ToUnixTimeMilliseconds(),
                    level = item.Level,
                    category = item.Category,
                    message = item.Message
                }).ToArray()
            });
        }

        private sealed class LogItem
        {
            public int Id { get; init; }
            public DateTime Timestamp { get; init; }
            public string Level { get; init; } = "INFO";
            public string Category { get; init; } = "";
            public string Message { get; set; } = "";
        }

        private sealed class LogCacheEntry
        {
            public string Path { get; init; } = "";
            public long Length { get; init; }
            public DateTime WrittenUtc { get; init; }
            public List<LogItem> Items { get; init; } = new();
        }

        private static readonly Dictionary<string, LogCacheEntry> LogCache = new(StringComparer.OrdinalIgnoreCase);

        private static FileInfo? FindNewestLogFile(string id)
        {
            string directory = InstanceStore.GetLogDirectory(id);
            if (!Directory.Exists(directory))
                return null;
            return new DirectoryInfo(directory)
                .GetFiles("*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
        }

        private static List<LogItem> GetParsedLog(string id, FileInfo file)
        {
            lock (LogCache)
            {
                if (LogCache.TryGetValue(id, out LogCacheEntry? cached) &&
                    string.Equals(cached.Path, file.FullName, StringComparison.OrdinalIgnoreCase) &&
                    cached.Length == file.Length &&
                    cached.WrittenUtc == file.LastWriteTimeUtc)
                {
                    return cached.Items;
                }
            }

            List<LogItem> parsed = ParseLogFile(file.FullName);
            lock (LogCache)
            {
                LogCache[id] = new LogCacheEntry
                {
                    Path = file.FullName,
                    Length = file.Length,
                    WrittenUtc = file.LastWriteTimeUtc,
                    Items = parsed
                };
            }
            return parsed;
        }

        private static List<LogItem> ParseLogFile(string path)
        {
            var items = new List<LogItem>();
            try
            {
                string text = ReadTailText(path, 768 * 1024);
                int nextId = 1;
                foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
                {
                    Match match = LogLinePattern.Match(raw);
                    if (!match.Success)
                    {
                        if (items.Count > 0 && raw.Length > 0)
                            items[^1].Message += "\n" + raw;
                        continue;
                    }

                    if (!DateTime.TryParseExact(match.Groups["ts"].Value, "yyyy-MM-dd HH:mm:ss.fff",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime timestamp))
                    {
                        timestamp = DateTime.Now;
                    }

                    items.Add(new LogItem
                    {
                        Id = nextId++,
                        Timestamp = timestamp,
                        Level = match.Groups["level"].Value.ToUpperInvariant(),
                        Category = match.Groups["cat"].Value,
                        Message = match.Groups["msg"].Value
                    });
                }
            }
            catch
            {
            }
            return items;
        }

        private static int LevelRank(string level) => level.ToUpperInvariant() switch
        {
            "TRACE" => 0,
            "DEBUG" => 1,
            "INFO" => 2,
            "WARN" => 3,
            "ERROR" => 4,
            "FATAL" => 5,
            "OFF" => 6,
            _ => 2
        };

        private static void HandleLogFiles(HttpListenerContext context, string id)
        {
            string directory = InstanceStore.GetLogDirectory(id);
            var files = new List<object>();
            if (Directory.Exists(directory))
            {
                foreach (FileInfo file in new DirectoryInfo(directory).GetFiles("*.log").OrderByDescending(item => item.LastWriteTimeUtc))
                {
                    files.Add(new
                    {
                        name = file.Name,
                        sizeBytes = file.Length,
                        modifiedLocal = file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    });
                }
            }

            PanelHost.WriteJson(context.Response, 200, new { ok = true, directory, files });
        }

        private static void HandleLogFile(HttpListenerContext context, string id, string query)
        {
            string name = GetQueryValue(query, "name");
            string? path = ResolveLogFile(id, name);
            if (path == null)
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = "找不到日志文件" });
                return;
            }

            FileInfo info = new(path);
            bool truncated = info.Length > 512 * 1024;
            string content = ReadTailText(path, 512 * 1024);
            PanelHost.WriteJson(context.Response, 200, new
            {
                ok = true,
                name = Path.GetFileName(path),
                truncated,
                content
            });
        }

        private static void HandleLogDownload(HttpListenerContext context, string id, string query)
        {
            string name = GetQueryValue(query, "name");
            string? path = ResolveLogFile(id, name);
            if (path == null)
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = "找不到日志文件" });
                return;
            }

            try
            {
                FileInfo info = new(path);
                string safeName = new string(info.Name.Where(ch => ch >= 32 && ch != '"' && ch != '\\').ToArray());
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/plain; charset=utf-8";
                context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{safeName}\"");
                context.Response.ContentLength64 = info.Length;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                HttpDownloader.CopyStream(stream, context.Response.OutputStream);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                try { PanelHost.WriteJson(context.Response, 500, new { ok = false, error = ex.Message }); } catch { }
            }
        }

        private static string? ResolveLogFile(string id, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            string fileName = Path.GetFileName(name.Trim());
            if (fileName.Length == 0 || !fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                return null;
            string directory = Path.GetFullPath(InstanceStore.GetLogDirectory(id));
            string full = Path.GetFullPath(Path.Combine(directory, fileName));
            if (!full.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return null;
            return File.Exists(full) ? full : null;
        }

        private static string ReadTailText(string path, int maxBytes)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            int toRead = (int)Math.Min(length, maxBytes);
            byte[] buffer = new byte[toRead];
            stream.Seek(length - toRead, SeekOrigin.Begin);
            int offset = 0;
            while (offset < toRead)
            {
                int read = stream.Read(buffer, offset, toRead - offset);
                if (read <= 0)
                    break;
                offset += read;
            }
            return Encoding.UTF8.GetString(buffer, 0, offset);
        }

        // ------------------------------------------------------------------ config

        private static void HandleConfigList(HttpListenerContext context, string id)
        {
            PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
            {
                var groups = ServerSettings.Snapshot()
                    .GroupBy(setting => setting.Group)
                    .Select(group => new
                    {
                        group = group.Key,
                        items = group.Select(setting => new
                        {
                            key = setting.Key,
                            label = setting.Label,
                            value = setting.Value,
                            kind = setting.Kind.ToString().ToLowerInvariant(),
                            needsRestart = setting.NeedsRestart,
                            required = setting.Required,
                            hint = setting.Hint,
                            choices = setting.Choices
                        }).ToArray()
                    }).ToArray();
                return new { ok = true, groups, offline = true };
            }));
        }

        private static void HandleConfigSet(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string key = GetString(body, "key");
            string value = GetString(body, "value");
            if (key.Length == 0)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "缺少 key" });
                return;
            }

            PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
            {
                string? error = ServerSettings.Set(key, value, out bool needsRestart);
                return new { ok = error == null, error = error ?? "", needsRestart, offline = true };
            }));
        }

        private static void HandleEditorOpen(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string path = GetString(body, "path");
            if (string.IsNullOrWhiteSpace(path))
                path = GetString(body, "file");

            PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
            {
                bool ok = TextEditorLauncher.OpenGui(InstanceContext.Root, path, out string message);
                return new { ok, message, editor = "textm", offline = true };
            }));
        }

        private static void HandleConfigImport(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string json = GetString(body, "json");
            if (string.IsNullOrWhiteSpace(json))
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "缺少配置 JSON" });
                return;
            }

            PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
            {
                bool ok = ConfigLoader.ImportJson(json, out string message, configureLogging: false);
                return new { ok, message, offline = true };
            }));
        }

        // ------------------------------------------------------------------ storage

        private static object BuildStorage(string id)
        {
            long free;
            try
            {
                free = new DriveInfo(Path.GetPathRoot(InstanceContext.SharedRoot) ?? "/").AvailableFreeSpace;
            }
            catch
            {
                free = 0;
            }

            // Resolve paths inside the instance scope, then walk the folders outside the
            // per-instance lock so large saves/backups never block other requests.
            var paths = WithInstance(id, () =>
            {
                ServerConfig config = ServerConfig.Current;
                return (
                    Saves: config.Paths.ResolveSavesRoot(),
                    Backups: BackupManager.ResolveBackupRoot(),
                    Logs: InstanceStore.GetLogDirectory(id),
                    Instance: InstanceStore.GetInstanceRoot(id));
            });
            var folders = new List<object>
            {
                MeasureFolder("存档", paths.Saves),
                MeasureFolder("备份", paths.Backups),
                MeasureFolder("日志", paths.Logs),
                MeasureFolder("实例", paths.Instance)
            };

            return new
            {
                ok = true,
                offline = true,
                freeBytes = free,
                freeText = FormatBytes(free),
                folders
            };
        }

        private static object MeasureFolder(string name, string path)
        {
            long bytes = 0;
            int files = 0;
            bool exists = Directory.Exists(path);
            if (exists)
            {
                try
                {
                    foreach (FileInfo file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        bytes += file.Length;
                        files++;
                    }
                }
                catch
                {
                }
            }
            return new
            {
                name,
                path,
                bytes,
                sizeText = FormatBytes(bytes),
                files,
                exists
            };
        }

        private static void HandleStorageCleanup(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string target = GetString(body, "target").ToLowerInvariant();
            int days = GetInt(body, "days");
            if (days <= 0)
                days = 30;
            if (target is not ("logs" or "backups" or "all"))
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "未知清理目标" });
                return;
            }

            var messages = new List<string>();
            long freed = 0;
            DateTime cutoff = DateTime.Now.AddDays(-Math.Clamp(days, 1, 3650));

            if (target is "logs" or "all")
            {
                string dir = InstanceStore.GetLogDirectory(id);
                var result = CleanupDirectory(dir, file =>
                    file.Name.StartsWith("server-", StringComparison.OrdinalIgnoreCase) ||
                    file.Name.StartsWith("crash-", StringComparison.OrdinalIgnoreCase), cutoff, "日志");
                messages.Add(result.Message);
                freed += result.Freed;
            }
            if (target is "backups" or "all")
            {
                string dir = WithInstance(id, () => BackupManager.ResolveBackupRoot());
                var result = CleanupDirectory(dir, file => file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase), cutoff, "备份");
                messages.Add(result.Message);
                freed += result.Freed;
            }

            PanelHost.WriteJson(context.Response, 200, new
            {
                ok = true,
                freedBytes = freed,
                freedText = FormatBytes(freed),
                message = string.Join(" ", messages)
            });
        }

        private static (int Deleted, long Freed, string Message) CleanupDirectory(
            string directory, Func<FileInfo, bool> filter, DateTime cutoff, string label)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return (0, 0, $"{label}目录不存在。");
            int deleted = 0;
            long freed = 0;
            try
            {
                foreach (FileInfo file in new DirectoryInfo(directory).GetFiles())
                {
                    if (!filter(file) || file.LastWriteTime >= cutoff)
                        continue;
                    try
                    {
                        long length = file.Length;
                        file.Delete();
                        deleted++;
                        freed += length;
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                return (deleted, freed, $"清理{label}失败：{ex.Message}");
            }
            return (deleted, freed, $"已清理 {deleted} 个{label}文件，释放 {FormatBytes(freed)}。");
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
            return $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB";
        }

        // ------------------------------------------------------------------ saves

        private static void HandleSavesList(HttpListenerContext context, string id)
        {
            PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
            {
                ServerConfig.PathsSection paths = ServerConfig.Current.Paths;
                string selected = paths.WorldSave ?? "";
                string next = paths.NextWorldSave ?? "";
                var saves = SaveSelection.ListSaves().Select(save => new
                {
                    folder = save.FolderName,
                    farm = save.FarmName,
                    host = save.HostName,
                    calendar = save.Calendar,
                    savedLocal = save.WrittenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    sizeBytes = save.SizeBytes,
                    active = false,
                    selected = string.Equals(save.FolderName, selected, StringComparison.OrdinalIgnoreCase),
                    next = string.Equals(save.FolderName, next, StringComparison.OrdinalIgnoreCase)
                }).ToArray();

                return new
                {
                    ok = true,
                    offline = true,
                    root = paths.ResolveSavesRoot(),
                    active = "",
                    selected,
                    next,
                    saves
                };
            }));
        }

        private static void HandleSavesAction(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string name = GetString(body, "name").Trim();
            bool confirm = GetBool(body, "confirm");

            PanelHost.WriteJson(context.Response, 200, WithInstance<object>(id, () =>
            {
                try
                {
                    ServerConfig config = ServerConfig.Current;
                    switch (action)
                    {
                        case "clear":
                        {
                            config.Paths.NextWorldSave = "";
                            ConfigLoader.MarkEdited("Paths.NextWorldSave");
                            bool saved = ConfigLoader.Save();
                            return saved
                                ? new { ok = true, error = "", message = "已取消下次启动排队" }
                                : new { ok = false, error = "写入配置失败", message = "" };
                        }
                        case "use":
                        {
                            SaveSelection.SaveInfo? match = SaveSelection.ListSaves()
                                .FirstOrDefault(save => string.Equals(save.FolderName, name, StringComparison.OrdinalIgnoreCase));
                            if (match == null)
                                return new { ok = false, error = $"找不到世界 '{name}'", message = "" };
                            config.Paths.NextWorldSave = match.FolderName;
                            ConfigLoader.MarkEdited("Paths.NextWorldSave");
                            bool saved = ConfigLoader.Save();
                            return saved
                                ? new { ok = true, error = "", message = $"已设为下次启动：{match.FolderName}" }
                                : new { ok = false, error = "写入配置失败", message = "" };
                        }
                        case "rename":
                        case "copy":
                        {
                            string newName = GetString(body, "newName").Trim();
                            SaveSelection.SaveInfo? save = SaveSelection.ListSaves()
                                .FirstOrDefault(candidate => string.Equals(candidate.FolderName, name, StringComparison.OrdinalIgnoreCase));
                            if (save == null)
                                return new { ok = false, error = $"找不到世界 '{name}'", message = "" };

                            string root = Path.GetFullPath(config.Paths.ResolveSavesRoot());
                            string sourceDir = Path.GetFullPath(Path.Combine(root, save.FolderName));
                            bool rename = action == "rename";
                            string targetName;
                            if (rename)
                            {
                                if (!IsSafeFolderName(newName))
                                    return new { ok = false, error = "世界名包含非法字符", message = "" };
                                if (string.Equals(newName, save.FolderName, StringComparison.OrdinalIgnoreCase))
                                    return new { ok = false, error = "新旧世界名相同", message = "" };
                                if (Directory.Exists(Path.Combine(root, newName)))
                                    return new { ok = false, error = $"世界 '{newName}' 已存在", message = "" };
                                targetName = newName;
                            }
                            else
                            {
                                targetName = $"{save.FolderName}_copy_{DateTime.Now:yyyyMMdd-HHmmss}";
                            }

                            string targetDir = Path.GetFullPath(Path.Combine(root, targetName));
                            if (rename) Directory.Move(sourceDir, targetDir);
                            else CopyDirectory(sourceDir, targetDir);

                            string newInner = Path.Combine(targetDir, targetName);
                            string oldInner = Path.Combine(targetDir, save.FolderName);
                            if (File.Exists(oldInner)) File.Move(oldInner, newInner, overwrite: true);
                            else if (File.Exists(oldInner + ".xml")) File.Move(oldInner + ".xml", newInner + ".xml", overwrite: true);

                            if (rename)
                            {
                                bool changed = false;
                                if (string.Equals(config.Paths.WorldSave, save.FolderName, StringComparison.OrdinalIgnoreCase))
                                {
                                    config.Paths.WorldSave = targetName;
                                    ConfigLoader.MarkEdited("Paths.WorldSave");
                                    changed = true;
                                }
                                if (string.Equals(config.Paths.NextWorldSave, save.FolderName, StringComparison.OrdinalIgnoreCase))
                                {
                                    config.Paths.NextWorldSave = targetName;
                                    ConfigLoader.MarkEdited("Paths.NextWorldSave");
                                    changed = true;
                                }
                                if (changed) ConfigLoader.Save();
                            }
                            return new
                            {
                                ok = true,
                                error = "",
                                message = rename ? $"已重命名为 '{targetName}'" : $"已复制为 '{targetName}'"
                            };
                        }
                        case "new":
                        {
                            string farmName = GetString(body, "farmName").Trim();
                            int farmType = GetInt(body, "farmType");
                            string seedText = GetString(body, "seed").Trim();
                            if (farmName.Length > 0) config.World.FarmName = farmName;
                            if (farmType >= 0 && farmType <= 7) config.World.FarmType = farmType;
                            if (ulong.TryParse(seedText, out ulong seed)) config.World.Seed = seed;
                            config.Paths.NextWorldSave = SaveSelection.NewWorldChoice;
                            ConfigLoader.MarkEdited("Paths.NextWorldSave");
                            bool saved = ConfigLoader.Save();
                            return saved
                                ? new { ok = true, error = "", message = "已排队新建世界，启动服务端后创建并载入。" }
                                : new { ok = false, error = "写入配置失败", message = "" };
                        }
                        case "delete":
                        {
                            if (!confirm)
                                return new { ok = false, error = "删除会永久移除存档，请再次确认", message = "" };
                            SaveSelection.SaveInfo? save = SaveSelection.ListSaves()
                                .FirstOrDefault(candidate => string.Equals(candidate.FolderName, name, StringComparison.OrdinalIgnoreCase));
                            if (save == null)
                                return new { ok = false, error = $"找不到世界 '{name}'", message = "" };

                            string root = Path.GetFullPath(config.Paths.ResolveSavesRoot());
                            string directory = Path.GetFullPath(Path.Combine(root, save.FolderName));
                            string rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                            if (!directory.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                                return new { ok = false, error = "世界路径无效", message = "" };
                            Directory.Delete(directory, recursive: true);
                            if (string.Equals(config.Paths.NextWorldSave, save.FolderName, StringComparison.OrdinalIgnoreCase))
                            {
                                config.Paths.NextWorldSave = "";
                                ConfigLoader.MarkEdited("Paths.NextWorldSave");
                                ConfigLoader.Save();
                            }
                            return new { ok = true, error = "", message = $"已删除世界 '{save.FolderName}'" };
                        }
                        default:
                            return new { ok = false, error = "未知操作", message = "" };
                    }
                }
                catch (Exception ex)
                {
                    return new { ok = false, error = ex.Message, message = "" };
                }
            }));
        }

        // ------------------------------------------------------------------ access

        private static object SnapshotAccessOffline(string id)
        {
            ServerConfig.AccessSection access = ServerConfig.Current.Access;
            var muted = ReadMuted(id);
            var ops = ReadOps(id);
            return new
            {
                whitelistEnabled = access.WhitelistEnabled,
                whitelist = access.Whitelist.ToArray(),
                muted = muted.ToArray(),
                banned = Array.Empty<object>(),
                ops = ops.Select(op => new { name = op.Name, id = op.Id }).ToArray()
            };
        }

        private static List<(string Name, long Id)> ReadOps(string id)
        {
            var list = new List<(string, long)>();
            string path = Path.Combine(InstanceStore.GetInstanceRoot(id), "ops.json");
            try
            {
                if (!File.Exists(path))
                    return list;
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (document.RootElement.TryGetProperty("Ops", out JsonElement ops) && ops.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement op in ops.EnumerateArray())
                    {
                        string name = op.TryGetProperty("Name", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                        long uid = op.TryGetProperty("UniqueMultiplayerID", out JsonElement u) && u.TryGetInt64(out long value) ? value : 0;
                        list.Add((name, uid));
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        private static List<string> ReadMuted(string id)
        {
            var list = new List<string>();
            string path = Path.Combine(InstanceStore.GetInstanceRoot(id), "muted.json");
            try
            {
                if (!File.Exists(path))
                    return list;
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (document.RootElement.TryGetProperty("Muted", out JsonElement muted) && muted.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in muted.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string value = item.GetString() ?? "";
                            if (!string.IsNullOrWhiteSpace(value))
                                list.Add(value.Trim());
                        }
                    }
                }
            }
            catch
            {
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        private static void WriteMuted(string id, IEnumerable<string> values)
        {
            string path = Path.Combine(InstanceStore.GetInstanceRoot(id), "muted.json");
            var payload = new { Muted = values.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList() };
            File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }

        private static void HandleAccessMutation(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string value = GetString(body, "value").Trim();

            PanelHost.WriteJson(context.Response, 200, WithInstance<object>(id, () =>
            {
                ServerConfig.AccessSection access = ServerConfig.Current.Access;
                switch (action)
                {
                    case "on":
                    case "off":
                        access.WhitelistEnabled = action == "on";
                        ConfigLoader.Save();
                        return new { ok = true, message = access.WhitelistEnabled ? "白名单已开启" : "白名单已关闭", access = SnapshotAccessOffline(id) };
                    case "add":
                        if (value.Length == 0)
                            return new { ok = false, error = "名字或 ID 不能为空", access = SnapshotAccessOffline(id) };
                        if (!access.Whitelist.Any(v => v.Equals(value, StringComparison.OrdinalIgnoreCase)))
                        {
                            access.Whitelist.Add(value);
                            ConfigLoader.Save();
                        }
                        return new { ok = true, message = $"已加入白名单：{value}", access = SnapshotAccessOffline(id) };
                    case "remove":
                    {
                        if (value.Length == 0)
                            return new { ok = false, error = "名字或 ID 不能为空", access = SnapshotAccessOffline(id) };
                        int removed = access.Whitelist.RemoveAll(v => v.Equals(value, StringComparison.OrdinalIgnoreCase));
                        if (removed > 0)
                            ConfigLoader.Save();
                        return new
                        {
                            ok = removed > 0,
                            message = removed > 0 ? $"已移出白名单：{value}" : $"{value} 不在白名单中",
                            access = SnapshotAccessOffline(id)
                        };
                    }
                    default:
                        return new { ok = false, error = "离线模式暂不支持该操作。", access = SnapshotAccessOffline(id) };
                }
            }));
        }

        private static void HandleMute(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string value = GetString(body, "value").Trim();
            if (value.Length == 0)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "名字或 ID 不能为空" });
                return;
            }

            lock (PanelHost.InstanceLock(id))
            {
                List<string> muted = ReadMuted(id);
                bool changed;
                if (action == "mute")
                {
                    changed = !muted.Any(v => v.Equals(value, StringComparison.OrdinalIgnoreCase));
                    if (changed) muted.Add(value);
                }
                else if (action == "unmute")
                {
                    changed = muted.RemoveAll(v => v.Equals(value, StringComparison.OrdinalIgnoreCase)) > 0;
                }
                else
                {
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "未知操作" });
                    return;
                }

                if (changed) WriteMuted(id, muted);
                string message = action == "mute"
                    ? (changed ? $"已禁言：{value}" : $"{value} 已在禁言名单中")
                    : (changed ? $"已解除禁言：{value}" : $"{value} 不在禁言名单中");
                object access = WithInstance(id, () => SnapshotAccessOffline(id));
                PanelHost.WriteJson(context.Response, 200, new { ok = true, message, access });
            }
        }

        // ------------------------------------------------------------------ backups

        private static void HandleBackupList(HttpListenerContext context, string id)
        {
            PanelHost.WriteJson(context.Response, 200, WithInstance(id, () =>
            {
                var items = BackupManager.ListBackups().Select(entry => new
                {
                    fileName = entry.FileName,
                    sizeBytes = entry.SizeBytes,
                    modifiedLocal = entry.ModifiedLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                }).ToArray();
                return new
                {
                    ok = true,
                    offline = true,
                    root = BackupManager.ResolveBackupRoot(),
                    items
                };
            }));
        }

        private static void HandleBackupCreate(HttpListenerContext context, string id)
        {
            var plan = WithInstance(id, () =>
            {
                ServerConfig config = ServerConfig.Current;
                string savesRoot = config.Paths.ResolveSavesRoot();
                string world = config.Paths.WorldSave ?? "";
                if (world.Length == 0 || world.Equals(SaveSelection.NewWorldChoice, StringComparison.OrdinalIgnoreCase) ||
                    !SaveManager.IsSafeSaveFolderName(world) ||
                    !Directory.Exists(Path.Combine(savesRoot, world)))
                {
                    world = SaveSelection.ListSaves().FirstOrDefault()?.FolderName ?? "";
                }
                return (SavesRoot: savesRoot, World: world, BackupRoot: BackupManager.ResolveBackupRoot(), Keep: Math.Max(1, config.Backup.Keep));
            });

            if (plan.World.Length == 0 || !SaveManager.IsSafeSaveFolderName(plan.World))
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "没有找到可备份的存档。" });
                return;
            }

            try
            {
                string source = Path.Combine(plan.SavesRoot, plan.World);
                string root = plan.BackupRoot;
                Directory.CreateDirectory(root);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                string target = Path.Combine(root, $"{plan.World}_{stamp}.zip");
                for (int suffix = 2; File.Exists(target); suffix++)
                    target = Path.Combine(root, $"{plan.World}_{stamp}-{suffix}.zip");
                string temp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    ZipFile.CreateFromDirectory(source, temp, CompressionLevel.Optimal, includeBaseDirectory: false);
                    File.Move(temp, target, overwrite: false);
                }
                catch
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                    throw;
                }

                foreach (FileInfo old in new DirectoryInfo(root)
                             .GetFiles($"{plan.World}_*.zip")
                             .OrderByDescending(f => f.LastWriteTimeUtc)
                             .Skip(plan.Keep))
                {
                    try { old.Delete(); } catch { }
                }

                PanelHost.WriteJson(context.Response, 200, new { ok = true, message = $"备份完成（离线）：{Path.GetFileName(target)}" });
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"备份失败：{ex.Message}" });
            }
        }

        private static void HandleBackupVerify(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name");
            if (name.Length == 0)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "缺少备份文件名" });
                return;
            }

            string? path = WithInstance(id, () => BackupManager.ResolveBackupFile(name));
            bool verified = BackupManager.VerifyPath(path, out string verifyMessage);
            PanelHost.WriteJson(context.Response, 200, new { ok = verified, message = verifyMessage });
        }

        private static void HandleBackupRestore(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name");
            if (name.Length == 0)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "缺少备份文件名", message = "", folder = "" });
                return;
            }

            try
            {
                var plan = WithInstance(id, () =>
                {
                    string savesRoot = ServerConfig.Current.Paths.ResolveSavesRoot();
                    string world = ServerConfig.Current.Paths.WorldSave ?? "";
                    if (string.IsNullOrWhiteSpace(world) ||
                        world.Equals(SaveSelection.NewWorldChoice, StringComparison.OrdinalIgnoreCase) ||
                        !SaveManager.IsSafeSaveFolderName(world))
                    {
                        world = "";
                    }
                    return (Path: BackupManager.ResolveBackupFile(name), World: world, SavesRoot: savesRoot);
                });

                string? folder = BackupManager.RestoreToNewWorldAt(
                    plan.Path,
                    plan.World.Length > 0 ? plan.World : "world",
                    plan.SavesRoot,
                    out string message);
                if (folder == null)
                {
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, error = "", message, folder = "" });
                    return;
                }

                string folderName = Path.GetFileName(folder);
                WithInstance(id, () =>
                {
                    ServerConfig.Current.Paths.NextWorldSave = folderName;
                    ConfigLoader.MarkEdited("Paths.NextWorldSave");
                    ConfigLoader.Save();
                    return true;
                });
                PanelHost.WriteJson(context.Response, 200, new
                {
                    ok = true,
                    error = "",
                    message = $"已恢复到 {folderName}，启动服务端后自动载入",
                    folder
                });
            }
            catch (Exception ex)
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, error = ex.Message, message = "", folder = "" });
            }
        }

        private static void HandleBackupDownload(HttpListenerContext context, string id, string query)
        {
            string name = GetQueryValue(query, "name");
            string? path = WithInstance(id, () => BackupManager.ResolveBackupFile(name));
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = "找不到备份文件" });
                return;
            }

            try
            {
                FileInfo info = new(path);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/zip";
                context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{info.Name}\"");
                context.Response.ContentLength64 = info.Length;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                HttpDownloader.CopyStream(stream, context.Response.OutputStream);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                try { PanelHost.WriteJson(context.Response, 500, new { ok = false, error = ex.Message }); } catch { }
            }
        }

        private static void HandleBackupUpload(HttpListenerContext context, string id)
        {
            string rawName = context.Request.Headers["X-File-Name"] ?? GetQueryValueFromRequest(context.Request, "name") ?? "";
            string name = Path.GetFileName(Uri.UnescapeDataString(rawName)).Trim();
            if (name.Length == 0 || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "只接受 .zip 备份文件" });
                return;
            }

            const long maxBytes = 512L * 1024 * 1024;
            if (context.Request.ContentLength64 > maxBytes)
            {
                PanelHost.WriteJson(context.Response, 413, new { ok = false, message = "备份文件超过 512MB" });
                return;
            }

            string root = WithInstance(id, () => BackupManager.ResolveBackupRoot());
            Directory.CreateDirectory(root);
            string tempPath = Path.Combine(root, ".upload-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                long total = HttpDownloader.CopyToFile(
                    context.Request.InputStream, tempPath, maxBytes, "备份文件超过 512MB");
                if (total == 0)
                {
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "上传内容为空" });
                    return;
                }

                try
                {
                    using ZipArchive archive = ZipFile.OpenRead(tempPath);
                    if (archive.Entries.Count == 0)
                    {
                        PanelHost.WriteJson(context.Response, 200, new { ok = false, message = "备份校验失败：压缩包为空。" });
                        return;
                    }
                }
                catch (Exception ex)
                {
                    PanelHost.WriteJson(context.Response, 200, new { ok = false, message = $"备份校验失败：{ex.Message}" });
                    return;
                }

                string target = Path.Combine(root, name);
                if (File.Exists(target))
                    target = Path.Combine(root, $"{Path.GetFileNameWithoutExtension(name)}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
                File.Move(tempPath, target);
                PanelHost.WriteJson(context.Response, 200, new
                {
                    ok = true,
                    name = Path.GetFileName(target),
                    message = $"已上传：{Path.GetFileName(target)}"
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

        // ------------------------------------------------------------------ frp (read-only / config)

        private static object BuildFrpOffline()
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            string executable = FrpManager.ResolveExecutable();
            string configPath = FrpManager.ResolveConfigPath();
            int localPort = config.LocalPort > 0 ? config.LocalPort : ServerConfig.Current.Network.Port;
            bool sakuraMode = config.SakuraTunnelId > 0 && !string.IsNullOrWhiteSpace(config.SakuraAccessKey);
            return new
            {
                ok = true,
                offline = true,
                enabled = config.Enabled,
                state = "Stopped",
                pid = 0,
                lastError = "",
                executablePath = executable,
                configPath,
                executableExists = executable.Length > 0 && File.Exists(executable),
                configExists = File.Exists(configPath),
                localAddress = config.LocalAddress,
                localPort,
                remotePort = config.RemotePort > 0 ? config.RemotePort : localPort,
                nodeHost = config.NodeHost,
                nodePort = config.NodePort,
                tunnelType = config.TunnelType,
                autoStart = config.AutoStart,
                restartOnExit = config.RestartOnExit,
                detectLoopback = config.DetectLoopback,
                loopback = true,
                sakuraMode,
                sakuraAccessKeySet = !string.IsNullOrWhiteSpace(config.SakuraAccessKey),
                sakuraTunnelId = config.SakuraTunnelId,
                sakuraAddress = "",
                domainAddress = "",
                recentOutput = Array.Empty<string>(),
                statusText = "服务端未启动（离线模式）",
                doctorText = "服务端未启动，FRP 需要在启动实例后控制；配置仍可在此查看。"
            };
        }

        private static void HandleFrpSakuraSave(HttpListenerContext context, string id)
        {
            JsonElement body = ReadJsonBody(context.Request);
            bool clearKey = GetBool(body, "clearKey");
            int tunnelId = GetInt(body, "tunnelId");
            string accessKey = GetString(body, "accessKey").Trim();

            PanelHost.WriteJson(context.Response, 200, WithInstance<object>(id, () =>
            {
                ServerConfig.FrpSection frp = ServerConfig.Current.Frp;
                frp.SakuraTunnelId = Math.Max(0, tunnelId);
                if (clearKey)
                {
                    frp.SakuraAccessKey = "";
                }
                else if (accessKey.Length > 0)
                {
                    frp.SakuraAccessKey = accessKey;
                    ConfigLoader.MarkEdited("Frp.SakuraAccessKey");
                }
                ConfigLoader.Save();
                return new { ok = true, message = "樱花 FRP 配置已保存，启动服务端后生效。" };
            }));
        }

        // ------------------------------------------------------------------ helpers

        private static bool IsSafeFolderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name is "." or "..")
                return false;
            if (name.Equals(SaveSelection.NewWorldChoice, StringComparison.OrdinalIgnoreCase))
                return false;
            return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                   !name.Contains(Path.DirectorySeparatorChar) && !name.Contains(Path.AltDirectorySeparatorChar);
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            foreach (string directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }

        private static string GetQueryValue(string query, string key)
        {
            if (string.IsNullOrEmpty(query))
                return "";
            string trimmed = query.TrimStart('?');
            foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string rawKey = eq >= 0 ? pair[..eq] : pair;
                if (!string.Equals(Uri.UnescapeDataString(rawKey), key, StringComparison.OrdinalIgnoreCase))
                    continue;
                return eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : "";
            }
            return "";
        }

        private static string? GetQueryValueFromRequest(HttpListenerRequest request, string key) =>
            request.QueryString[key];

        private static long ParseLong(string? text, long fallback = 0) =>
            long.TryParse(text, out long value) ? value : fallback;

        private static string ReadBodyLimited(HttpListenerRequest request, int maxBytes)
        {
            if (request.ContentLength64 > maxBytes)
                throw new InvalidOperationException("request body too large");
            using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
            var buffer = new char[4096];
            var text = new StringBuilder();
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (text.Length + read > maxBytes)
                    throw new InvalidOperationException("request body too large");
                text.Append(buffer, 0, read);
            }
            return text.ToString();
        }

        private static JsonElement ReadJsonBody(HttpListenerRequest request)
        {
            try
            {
                string text = ReadBodyLimited(request, 1024 * 1024);
                if (string.IsNullOrWhiteSpace(text))
                    return default;
                using JsonDocument document = JsonDocument.Parse(text);
                return document.RootElement.Clone();
            }
            catch
            {
                return default;
            }
        }

        private static string GetString(JsonElement body, string name)
        {
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out JsonElement element))
            {
                if (element.ValueKind == JsonValueKind.String)
                    return element.GetString() ?? "";
                if (element.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    return element.ToString();
            }
            return "";
        }

        private static int GetInt(JsonElement body, string name)
        {
            string text = GetString(body, name);
            return int.TryParse(text, out int value) ? value : 0;
        }

        private static bool GetBool(JsonElement body, string name)
        {
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out JsonElement element))
            {
                if (element.ValueKind == JsonValueKind.True) return true;
                if (element.ValueKind == JsonValueKind.False) return false;
                if (element.ValueKind == JsonValueKind.String)
                    return bool.TryParse(element.GetString(), out bool value) && value;
            }
            return false;
        }
    }
}
