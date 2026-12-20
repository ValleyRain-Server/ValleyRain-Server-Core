#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using StardewValley;
using ValleyRain.Smapi;

namespace ValleyRain
{
    /// <summary>
    /// WebUI half of <see cref="RemoteApi"/>: JSON endpoints under <c>/api/*</c> and static
    /// assets from the <c>webui</c> folder beside the executable. All game-state mutations are
    /// marshalled onto the authoritative simulation thread.
    /// </summary>
    internal static partial class RemoteApi
    {
        // ------------------------------------------------------------------ routing

        private static void HandleWeb(HttpListenerContext context, string path)
        {
            HttpListenerRequest request = context.Request;
            ApplySecurityHeaders(context.Response);

            if (request.ContentLength64 > 1024 * 1024 &&
                !string.Equals(path, "/api/backups/upload", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(path, "/api/plugins/upload", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(context.Response, 413, new { ok = false, error = "request body too large" });
                return;
            }

            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                if (!AuthorizeApi(request, out bool blocked))
                {
                    if (blocked)
                    {
                        WriteJson(context.Response, 429, new { ok = false, error = "too many failed attempts; try again later" });
                        return;
                    }

                    bool required = !string.IsNullOrWhiteSpace(ServerConfig.Current.Remote.Token);
                    WriteJson(context.Response, 401,
                        new { ok = false, error = "unauthorized", authRequired = required });
                    return;
                }

                if (!IsPost(request) && PostOnlyApiPaths.Contains(path))
                {
                    WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                    return;
                }

                if (IsPost(request))
                {
                    string queryKeys = string.Join(",", request.QueryString.AllKeys.Where(key => key != null));
                    AuditLog.Write(ClientIp(request), "POST " + path, queryKeys);
                }

                RouteApi(context, path.ToLowerInvariant());
                return;
            }

            ServeStatic(context, path);
        }

        private static void RouteApi(HttpListenerContext context, string path)
        {
            switch (path)
            {
                case "/api/ping":
                    WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        authRequired = !string.IsNullOrWhiteSpace(ServerConfig.Current.Remote.Token),
                        version = Banner.Version
                    });
                    return;

                case "/api/overview":
                    HandleMain(context, BuildOverview);
                    return;

                case "/api/commands":
                    HandleCommands(context);
                    return;

                case "/api/plugins/repo":
                    HandlePluginRepositorySearch(context);
                    return;

                case "/api/logs":
                    HandleLogs(context);
                    return;

                case "/api/metrics/history":
                    HandleMetricsHistory(context);
                    return;

                case "/api/logs/files":
                    HandleLogFiles(context);
                    return;

                case "/api/logs/file":
                    HandleLogFileContent(context);
                    return;

                case "/api/logs/download":
                    HandleLogDownload(context);
                    return;

                case "/api/update":
                    if (IsPost(context.Request))
                        HandleUpdateCheck(context);
                    else
                        HandleUpdateStatus(context);
                    return;

                case "/api/update/download":
                    HandleUpdateDownload(context);
                    return;

                case "/api/saves":
                    if (IsPost(context.Request))
                        HandleSavesAction(context);
                    else
                        HandleSavesList(context);
                    return;

                case "/api/access":
                    if (IsPost(context.Request))
                        HandleAccess(context);
                    else
                        HandleMain(context, () => new { ok = true, access = SnapshotAccess() });
                    return;

                case "/api/access/mute":
                    HandleMute(context);
                    return;

                case "/api/editor/open":
                    HandleEditorOpen(context);
                    return;

                case "/api/editor/files":
                    HandleEditorFiles(context);
                    return;

                case "/api/config":
                    if (IsPost(context.Request))
                        HandleConfigSet(context);
                    else
                        HandleConfigList(context);
                    return;

                case "/api/config/export":
                    HandleConfigExport(context);
                    return;

                case "/api/config/import":
                    HandleConfigImport(context);
                    return;

                case "/api/config/reset":
                    HandleConfigReset(context);
                    return;

                case "/api/backups":
                    HandleBackupList(context);
                    return;

                case "/api/backups/create":
                    HandleBackupCreate(context);
                    return;

                case "/api/backups/verify":
                    HandleBackupVerify(context);
                    return;

                case "/api/backups/restore":
                    HandleBackupRestore(context);
                    return;

                case "/api/backups/download":
                    HandleBackupDownload(context);
                    return;

                case "/api/backups/upload":
                    HandleBackupUpload(context);
                    return;

                case "/api/storage":
                    HandleStorage(context);
                    return;

                case "/api/storage/cleanup":
                    HandleStorageCleanup(context);
                    return;

                case "/api/frp":
                    HandleMain(context, BuildFrp);
                    return;

                case "/api/frp/config":
                    WriteJson(context.Response, 200, new { ok = true, text = FrpManager.BuildTemplate() });
                    return;

                case "/api/frp/action":
                    HandleFrpAction(context);
                    return;

                case "/api/frp/sakura":
                    HandleFrpSakura(context);
                    return;

                case "/api/frp/sakura/panel":
                    HandleSakuraPanel(context);
                    return;

                case "/api/frp/sakura/create":
                    HandleSakuraCreate(context);
                    return;

                case "/api/plugins":
                    HandlePluginsList(context);
                    return;

                case "/api/mods":
                    HandleModsList(context);
                    return;

                case "/api/mods/config":
                    if (IsPost(context.Request))
                        HandleModConfigSet(context);
                    else
                        HandleModConfigGet(context);
                    return;

                case "/api/mods/market/status":
                    HandleModMarketStatus(context);
                    return;

                case "/api/mods/market/search":
                    HandleModMarketSearch(context);
                    return;

                case "/api/mods/market/install":
                    HandleModMarketInstall(context);
                    return;

                case "/api/mods/market/install-nxm":
                    HandleModMarketInstallNxm(context);
                    return;

                case "/api/mods/market/install-url":
                    HandleModMarketInstallUrl(context);
                    return;

                case "/api/mods/market/nexus/browser":
                    HandleModMarketNexusBrowser(context);
                    return;

                case "/api/mods/market/update":
                    HandleModMarketUpdate(context);
                    return;

                case "/api/mods/market/remove":
                    HandleModMarketRemove(context);
                    return;

                case "/api/mods/market/config":
                    if (IsPost(context.Request))
                        HandleModMarketConfigSet(context);
                    else
                        HandleModMarketConfigGet(context);
                    return;

                case "/api/mods/market/sync":
                    HandleModMarketSync(context);
                    return;

                case "/api/mods/market/disable":
                    HandleModEnabled(context, enable: false);
                    return;

                case "/api/mods/market/enable":
                    HandleModEnabled(context, enable: true);
                    return;

                case "/api/mods/trash":
                    if (IsPost(context.Request))
                        HandleModsTrashAction(context);
                    else
                        HandleModsTrashList(context);
                    return;

                case "/api/plugins/action":
                    HandlePluginsAction(context);
                    return;

                case "/api/plugins/config":
                    if (IsPost(context.Request))
                        HandlePluginConfigSet(context);
                    else
                        HandlePluginConfigGet(context);
                    return;

                case "/api/plugins/logs":
                    HandlePluginLogs(context);
                    return;

                case "/api/plugins/upload":
                    HandlePluginUpload(context);
                    return;

                case "/api/plugins/web/panels":
                    HandlePluginWebPanels(context);
                    return;

                case "/api/plugins/web/action":
                    HandlePluginWebAction(context);
                    return;

                case "/api/plugins/web/resource":
                    HandlePluginWebResource(context);
                    return;

                case "/api/plugins/permissions":
                    if (IsPost(context.Request))
                        HandlePluginPermissionSet(context);
                    else
                        HandlePluginPermissionGet(context);
                    return;

                case "/api/command":
                    HandleWebCommand(context);
                    return;

                case "/api/server/action":
                    HandleServerAction(context);
                    return;

                case "/api/world/action":
                    HandleWorldAction(context);
                    return;

                default:
                    WriteJson(context.Response, 404, new { ok = false, error = "unknown api" });
                    return;
            }
        }

        private static bool IsPost(HttpListenerRequest request) =>
            string.Equals(request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

        /// <summary>State-changing API paths that must never be triggered by a simple GET.</summary>
        private static readonly HashSet<string> PostOnlyApiPaths = new(StringComparer.OrdinalIgnoreCase)
        {
            "/api/config/import",
            "/api/config/reset",
            "/api/backups/create",
            "/api/backups/verify",
            "/api/backups/restore",
            "/api/backups/upload",
            "/api/storage/cleanup",
            "/api/frp/action",
            "/api/frp/sakura",
            "/api/frp/sakura/create",
            "/api/plugins/action",
            "/api/plugins/upload",
            "/api/plugins/web/action",
            "/api/mods/market/install",
            "/api/mods/market/install-nxm",
            "/api/mods/market/install-url",
            "/api/mods/market/update",
            "/api/mods/market/remove",
            "/api/mods/market/sync",
            "/api/mods/market/disable",
            "/api/mods/market/enable",
            "/api/mods/market/nexus/browser",
            "/api/command",
            "/api/server/action",
            "/api/world/action",
            "/api/editor/open"
        };

        private sealed class AuthFailureState
        {
            public int Count;
            public long FirstMs;
            public long BlockedUntilMs;
        }

        private const int AuthFailureLimit = 20;
        private const int AuthWindowMs = 5 * 60 * 1000;
        private const int AuthBlockMs = 5 * 60 * 1000;

        private static readonly object AuthSync = new();
        private static readonly Dictionary<string, AuthFailureState> AuthFailures = new(StringComparer.Ordinal);
        private static readonly Stopwatch AuthClock = Stopwatch.StartNew();

        private static bool AuthorizeApi(HttpListenerRequest request, out bool blocked)
        {
            blocked = false;
            string client = request.RemoteEndPoint?.Address?.ToString() ?? "unknown";

            lock (AuthSync)
            {
                if (AuthFailures.TryGetValue(client, out AuthFailureState? state) &&
                    state.BlockedUntilMs > AuthClock.ElapsedMilliseconds)
                {
                    blocked = true;
                    return false;
                }
            }

            string token = ServerConfig.Current.Remote.Token ?? "";
            bool ok;
            if (!string.IsNullOrWhiteSpace(token))
            {
                string? provided = request.Headers["X-Auth-Token"] ?? request.QueryString["token"];
                ok = string.Equals(provided, token, StringComparison.Ordinal);
            }
            else
            {
                // No token configured: only loopback clients may use the dashboard API.
                ok = request.RemoteEndPoint != null && IPAddress.IsLoopback(request.RemoteEndPoint.Address);
            }

            if (ok)
            {
                lock (AuthSync)
                    AuthFailures.Remove(client);
                return true;
            }

            NoteAuthFailure(client);
            return false;
        }

        private static void NoteAuthFailure(string client)
        {
            long now = AuthClock.ElapsedMilliseconds;
            lock (AuthSync)
            {
                if (!AuthFailures.TryGetValue(client, out AuthFailureState? state) || now - state.FirstMs > AuthWindowMs)
                {
                    state = new AuthFailureState { FirstMs = now };
                    AuthFailures[client] = state;
                }

                state.Count++;
                if (state.Count >= AuthFailureLimit)
                {
                    state.Count = 0;
                    state.FirstMs = now;
                    state.BlockedUntilMs = now + AuthBlockMs;
                }

                if (AuthFailures.Count > 1024)
                    AuthFailures.Clear();
            }
        }

        private static void HandleMain(HttpListenerContext context, Func<object> build)
        {
            try
            {
                object result = RunOnMainThread(build, 20000);
                WriteJson(context.Response, 200, result);
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, error = "timeout" });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        // ------------------------------------------------------------------ overview

        private static object BuildOverview()
        {
            HeadlessGameServer? server = Program.ActiveServer;
            var players = new List<object>();

            if (server != null)
            {
                foreach (var pair in server.ActivePeers)
                {
                    Game1.otherFarmers.TryGetValue(pair.Key, out Farmer? farmer);
                    players.Add(new
                    {
                        id = pair.Key,
                        name = farmer?.Name ?? "?",
                        location = farmer?.currentLocation?.NameOrUniqueName ?? "?",
                        tileX = (int)((farmer?.Position.X ?? 0f) / 64f),
                        tileY = (int)((farmer?.Position.Y ?? 0f) / 64f),
                        pingMs = Math.Round(server.getPingToClient(pair.Key)),
                        isOp = OpStore.IsOp(farmer?.Name ?? "", pair.Key)
                    });
                }
            }

            double workingSetMb = 0, gcHeapMb = 0;
            int threads = 0;
            try
            {
                using Process process = Process.GetCurrentProcess();
                workingSetMb = process.WorkingSet64 / 1024.0 / 1024.0;
                threads = process.Threads.Count;
                gcHeapMb = GC.GetTotalMemory(false) / 1024.0 / 1024.0;
            }
            catch
            {
            }

            return new
            {
                ok = true,
                version = Banner.Version,
                world = SaveManager.ActiveWorldFolder,
                calendar = $"{Game1.currentSeason} {Game1.dayOfMonth}, Y{Game1.year} {Game1.timeOfDay:0000}",
                year = Game1.year,
                season = Game1.currentSeason,
                day = Game1.dayOfMonth,
                timeOfDay = Game1.timeOfDay,
                playersOnline = server?.ActivePeerCount ?? 0,
                maxPlayers = ServerConfig.Current.World.MaxFarmhands,
                tickCount = SimulationLoop.TickCount,
                lastTickMs = Math.Round(SimulationLoop.LastTickMs, 2),
                averageTickMs = Math.Round(SimulationLoop.AverageTickMs, 2),
                slowTickCount = SimulationLoop.SlowTickCount,
                uptimeSeconds = UptimeSeconds(),
                timePaused = SimulationLoop.TimePaused,
                maintenance = new
                {
                    enabled = ServerConfig.Current.Maintenance.Enabled,
                    nextRestart = MaintenanceScheduler.NextRestartLocal,
                    warnMinutes = ServerConfig.Current.Maintenance.WarnMinutes
                },
                net = new
                {
                    sentKBps = Math.Round(server?.LastSentKBps ?? 0, 1),
                    recvKBps = Math.Round(server?.LastReceivedKBps ?? 0, 1),
                    packetsSent = server?.PacketsSent ?? 0,
                    packetsReceived = server?.PacketsReceived ?? 0,
                    bytesSent = server?.BytesSent ?? 0,
                    bytesReceived = server?.BytesReceived ?? 0
                },
                memory = new
                {
                    workingSetMB = Math.Round(workingSetMb, 1),
                    gcHeapMB = Math.Round(gcHeapMb, 1),
                    threads
                },
                frp = new
                {
                    enabled = ServerConfig.Current.Frp.Enabled,
                    state = FrpManager.State.ToString(),
                    pid = FrpManager.ProcessId,
                    loopback = FrpManager.AllPeersLoopback(server)
                },
                players
            };
        }

        // ------------------------------------------------------------------ logs / update

        /// <summary>Command catalog for the WebUI console's completion list.</summary>
        private static void HandleCommands(HttpListenerContext context)
        {
            var commands = Program.CommandRegistry.Commands
                .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
                .Select(command => new
                {
                    name = command.Name,
                    usage = command.Usage,
                    description = command.Description,
                    aliases = command.Aliases,
                    permission = command.Permission.ToString(),
                    scope = command.Scope.ToString()
                })
                .ToArray();
            WriteJson(context.Response, 200, new { ok = true, commands });
        }

        /// <summary>Searches every configured plugin repository for the WebUI market tab.</summary>
        private static void HandlePluginRepositorySearch(HttpListenerContext context)
        {
            string query = context.Request.QueryString["q"] ?? "";
            IReadOnlyList<PluginRepositorySource> sources = PluginRepository.LoadSources();
            if (sources.Count == 0)
            {
                WriteJson(context.Response, 200, new
                {
                    ok = true,
                    sources = 0,
                    plugins = Array.Empty<object>(),
                    errors = new[] { "没有配置插件仓库：先用 plugins repo add <名字> <索引 URL> 添加。" }
                });
                return;
            }

            IReadOnlyList<PluginRepositoryEntry> entries = PluginRepository.Search(query, out IReadOnlyList<string> errors);
            IReadOnlyList<DiscoveredPlugin> discovered = PluginHost.Discovered;
            var plugins = entries.Select(entry =>
            {
                DiscoveredPlugin? installed = discovered
                    .Where(plugin =>
                        string.Equals(plugin.Name, entry.Name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(plugin.PackageName, entry.Name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(plugin => plugin.Status == PluginStatus.Loaded ? 0 : 1)
                    .FirstOrDefault();

                string installedVersion = installed?.Version ?? "";
                bool updateAvailable = installed != null &&
                                       PluginVersion.Compare(entry.Version, installedVersion) > 0;
                string state = installed == null ? "available" : updateAvailable ? "update" : "installed";

                return new
                {
                    repository = entry.Repository,
                    name = entry.Name,
                    version = entry.Version,
                    author = entry.Author,
                    description = entry.Description,
                    url = entry.Url,
                    homepage = entry.Homepage,
                    sha256 = entry.Sha256,
                    permissions = entry.Permissions,
                    dependencies = entry.Dependencies,
                    tags = entry.Tags,
                    installed = installed != null,
                    installedVersion,
                    installedStatus = installed?.Status.ToString().ToLowerInvariant() ?? "",
                    updateAvailable,
                    state
                };
            }).ToArray();

            WriteJson(context.Response, 200, new { ok = true, sources = sources.Count, plugins, errors });
        }

        private static void HandleLogs(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            long since = ParseLong(request.QueryString["since"]);
            long limitValue = ParseLong(request.QueryString["limit"], 300);
            int limit = (int)Math.Clamp(limitValue, 1, 1000);

            LogLevel minimum = LogLevel.Trace;
            string? levelText = request.QueryString["level"];
            if (!string.IsNullOrWhiteSpace(levelText) && !Log.TryParseLevel(levelText, out minimum))
                minimum = LogLevel.Trace;

            string category = request.QueryString["category"] ?? "";
            LogRecord[] records = Log.Recent(since, limit, minimum, category);

            var items = records.Select(record => new
            {
                id = record.Id,
                time = record.Timestamp.ToString("HH:mm:ss.fff"),
                timestamp = record.Timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                ts = ((DateTimeOffset)record.Timestamp).ToUnixTimeMilliseconds(),
                level = record.Level.ToString(),
                category = record.Category,
                message = record.Message
            }).ToArray();

            WriteJson(context.Response, 200, new
            {
                ok = true,
                file = Log.CurrentLogFile,
                fileEnabled = Log.FileLoggingEnabled,
                nextId = Log.LastRecordId,
                items
            });
        }

        private static void HandleLogFiles(HttpListenerContext context)
        {
            var files = Log.ListLogFiles()
                .Select(file => new
                {
                    name = file.Name,
                    sizeBytes = file.SizeBytes,
                    modifiedLocal = file.ModifiedLocal.ToString("yyyy-MM-dd HH:mm:ss")
                })
                .ToArray();

            WriteJson(context.Response, 200, new
            {
                ok = true,
                directory = Log.LogDirectory,
                files
            });
        }

        private static void HandleLogFileContent(HttpListenerContext context)
        {
            string name = context.Request.QueryString["name"] ?? "";
            string? path = Log.ResolveLogFile(name);
            if (path == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "找不到日志文件" });
                return;
            }

            (string content, bool truncated) = Log.ReadLogFileTail(path);
            WriteJson(context.Response, 200, new
            {
                ok = true,
                name = Path.GetFileName(path),
                truncated,
                content
            });
        }

        private static void HandleLogDownload(HttpListenerContext context)
        {
            string name = context.Request.QueryString["name"] ?? "";
            string? path = Log.ResolveLogFile(name);
            if (path == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "找不到日志文件" });
                return;
            }

            try
            {
                var info = new FileInfo(path);
                string safeName = new string(info.Name.Where(ch => ch >= 32 && ch != '"' && ch != '\\').ToArray());

                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/plain; charset=utf-8";
                context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{safeName}\"");
                context.Response.ContentLength64 = info.Length;
                // The current daily log is held open by the writer; allow shared read and copy
                // exactly the length advertised so concurrent appends cannot overflow it.
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                {
                    var buffer = new byte[256 * 1024];
                    long remaining = info.Length;
                    while (remaining > 0)
                    {
                        int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (read <= 0)
                            break;
                        context.Response.OutputStream.Write(buffer, 0, read);
                        remaining -= read;
                    }
                }
                context.Response.Close();
            }
            catch (Exception ex)
            {
                try { WriteJson(context.Response, 500, new { ok = false, error = ex.Message }); } catch { }
            }
        }

        private static void HandleMetricsHistory(HttpListenerContext context)
        {
            var samples = MetricsHistory.Snapshot()
                .Select(sample => new
                {
                    ts = sample.TimestampMs,
                    players = sample.Players,
                    tickMs = Math.Round(sample.TickMs, 2),
                    memoryMB = Math.Round(sample.MemoryMb, 1),
                    sentKBps = Math.Round(sample.SentKBps, 1),
                    recvKBps = Math.Round(sample.ReceivedKBps, 1)
                })
                .ToArray();

            WriteJson(context.Response, 200, new { ok = true, intervalSeconds = 10, samples });
        }

        private static void HandleUpdateStatus(HttpListenerContext context)
        {
            ServerConfig.UpdateSection config = ServerConfig.Current.Update;
            UpdateChecker.UpdateResult? result = UpdateChecker.LastResult;

            object? payload = null;
            if (result != null)
            {
                payload = new
                {
                    checkedNow = result.Checked,
                    updateAvailable = result.UpdateAvailable,
                    currentVersion = result.CurrentVersion,
                    latestVersion = result.LatestVersion,
                    source = result.Source,
                    url = result.Url ?? "",
                    assetName = result.AssetName ?? "",
                    assetSize = result.AssetSize,
                    error = result.Error ?? ""
                };
            }

            WriteJson(context.Response, 200, new
            {
                ok = true,
                checking = UpdateChecker.IsChecking,
                enabled = config.Enabled,
                repository = config.Repository,
                result = payload
            });
        }

        private static void HandleUpdateCheck(HttpListenerContext context)
        {
            ServerConfig.UpdateSection config = ServerConfig.Current.Update;
            if (!config.Enabled || string.IsNullOrWhiteSpace(config.Repository))
            {
                WriteJson(context.Response, 200, new
                {
                    ok = false,
                    error = "未启用更新检查或未配置 Update.Repository（owner/repo）。"
                });
                return;
            }

            UpdateChecker.CheckInBackground();
            WriteJson(context.Response, 200, new { ok = true, checking = true });
        }

        private static void HandleUpdateDownload(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name").Trim();
            bool ok = UpdateChecker.DownloadLatestAsset(name.Length > 0 ? name : null, out string message);
            WriteJson(context.Response, 200, new { ok, message });
        }

        private static long ParseLong(string? text, long fallback = 0)
        {
            return long.TryParse(text, out long value) ? value : fallback;
        }

        // ------------------------------------------------------------------ access

        private static object SnapshotAccess()
        {
            ServerConfig.AccessSection access = ServerConfig.Current.Access;
            var banned = Game1.bannedUsers
                .Select(pair => new { ip = pair.Key, name = pair.Value })
                .ToArray();

            return new
            {
                whitelistEnabled = access.WhitelistEnabled,
                whitelist = access.Whitelist.ToArray(),
                muted = AccessControl.MutedEntries,
                banned,
                ops = OpStore.Entries
                    .Select(entry => new { name = entry.Name, id = entry.UniqueMultiplayerID })
                    .ToArray()
            };
        }

        private static void HandleAccess(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string value = GetString(body, "value");

            try
            {
                object result = RunOnMainThread(() => MutateAccess(action, value), 20000);
                WriteJson(context.Response, 200, result);
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        private static object MutateAccess(string action, string value)
        {
            ServerConfig.AccessSection access = ServerConfig.Current.Access;
            value = (value ?? "").Trim();

            switch (action)
            {
                case "on":
                    access.WhitelistEnabled = true;
                    ConfigLoader.Save();
                    return new { ok = true, message = "白名单已开启", access = SnapshotAccess() };

                case "off":
                    access.WhitelistEnabled = false;
                    ConfigLoader.Save();
                    return new { ok = true, message = "白名单已关闭", access = SnapshotAccess() };

                case "add":
                    if (value.Length == 0)
                        return new { ok = false, error = "名字或 ID 不能为空", access = SnapshotAccess() };
                    if (!access.Whitelist.Any(v => v.Equals(value, StringComparison.OrdinalIgnoreCase)))
                    {
                        access.Whitelist.Add(value);
                        ConfigLoader.Save();
                    }
                    return new { ok = true, message = $"已加入白名单：{value}", access = SnapshotAccess() };

                case "remove":
                    if (value.Length == 0)
                        return new { ok = false, error = "名字或 ID 不能为空", access = SnapshotAccess() };
                    int removed = access.Whitelist.RemoveAll(v => v.Equals(value, StringComparison.OrdinalIgnoreCase));
                    if (removed > 0)
                        ConfigLoader.Save();
                    return new
                    {
                        ok = removed > 0,
                        message = removed > 0 ? $"已移出白名单：{value}" : $"{value} 不在白名单中",
                        access = SnapshotAccess()
                    };

                case "unban":
                    if (value.Length == 0)
                        return new { ok = false, error = "IP 不能为空", access = SnapshotAccess() };
                    bool banned = Game1.bannedUsers.Remove(value);
                    return new
                    {
                        ok = banned,
                        message = banned ? $"已解除封禁：{value}" : $"未找到封禁记录：{value}",
                        access = SnapshotAccess()
                    };

                default:
                    return new { ok = false, error = "未知操作", access = SnapshotAccess() };
            }
        }

        private static void HandleMute(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string value = GetString(body, "value").Trim();

            object result = RunOnMainThread<object>(() =>
            {
                if (value.Length == 0)
                    return new { ok = false, error = "名字或 ID 不能为空", access = SnapshotAccess() };

                bool changed = action switch
                {
                    "mute" => AccessControl.Mute(value),
                    "unmute" => AccessControl.Unmute(value),
                    _ => false
                };

                string message = action switch
                {
                    "mute" => changed ? $"已禁言：{value}" : $"{value} 已在禁言名单中",
                    "unmute" => changed ? $"已解除禁言：{value}" : $"{value} 不在禁言名单中",
                    _ => "未知操作"
                };

                return new
                {
                    ok = action is "mute" or "unmute",
                    message,
                    access = SnapshotAccess()
                };
            }, 20000);

            WriteJson(context.Response, 200, result);
        }

        // ------------------------------------------------------------------ config

        private static void HandleConfigList(HttpListenerContext context)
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
                })
                .ToArray();

            WriteJson(context.Response, 200, new { ok = true, groups });
        }

        private static void HandleConfigSet(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string key = GetString(body, "key");
            string value = GetString(body, "value");

            if (key.Length == 0)
            {
                WriteJson(context.Response, 200, new { ok = false, error = "缺少 key" });
                return;
            }

            try
            {
                object result = RunOnMainThread(() =>
                {
                    string? error = ServerSettings.Set(key, value, out bool needsRestart);
                    return new { ok = error == null, error = error ?? "", needsRestart };
                }, 20000);
                WriteJson(context.Response, 200, result);
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        // ------------------------------------------------------------------ backups

        private static void HandleConfigExport(HttpListenerContext context)
        {
            WriteJson(context.Response, 200, new
            {
                ok = true,
                json = ConfigLoader.ExportJson()
            });
        }

        private static void HandleConfigImport(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string json = GetString(body, "json");
            if (string.IsNullOrWhiteSpace(json))
            {
                WriteJson(context.Response, 200, new { ok = false, message = "缺少配置 JSON" });
                return;
            }

            try
            {
                var result = RunOnMainThread(() =>
                {
                    bool ok = ConfigLoader.ImportJson(json, out string message);
                    return new { ok, message };
                }, 30000);
                WriteJson(context.Response, 200, result);
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, message = "导入配置超时" });
            }
        }

        private static void HandleConfigReset(HttpListenerContext context)
        {
            try
            {
                var result = RunOnMainThread(() =>
                {
                    bool ok = ConfigLoader.ResetToDefaults(out string message);
                    return new { ok, message };
                }, 30000);
                WriteJson(context.Response, 200, result);
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, message = "恢复默认配置超时" });
            }
        }

        private static void HandleBackupList(HttpListenerContext context)
        {
            var items = BackupManager.ListBackups()
                .Select(entry => new
                {
                    fileName = entry.FileName,
                    sizeBytes = entry.SizeBytes,
                    modifiedLocal = entry.ModifiedLocal.ToString("yyyy-MM-dd HH:mm:ss")
                })
                .ToArray();

            WriteJson(context.Response, 200, new
            {
                ok = true,
                root = BackupManager.ResolveBackupRoot(),
                items
            });
        }

        private static void HandleBackupCreate(HttpListenerContext context)
        {
            bool saved;
            try
            {
                saved = RunOnMainThread(() => SaveManager.WriteWorldSave(), 90000);
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 200, new { ok = false, message = "保存世界超时，未创建备份" });
                return;
            }

            if (!saved)
            {
                WriteJson(context.Response, 200, new { ok = false, message = "保存世界失败，未创建备份" });
                return;
            }

            // Zipping happens on the listener thread so the simulation loop keeps ticking.
            bool ok = BackupManager.BackupNow("WebUI");
            WriteJson(context.Response, 200, new
            {
                ok,
                message = ok ? "备份完成" : "备份失败，详情见服务端日志。"
            });
        }

        private static void HandleBackupVerify(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name");
            if (name.Length == 0)
            {
                WriteJson(context.Response, 200, new { ok = false, error = "缺少备份文件名" });
                return;
            }

            bool ok = BackupManager.Verify(name, out string message);
            WriteJson(context.Response, 200, new { ok, message });
        }

        private static void HandleBackupRestore(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name");
            if (name.Length == 0)
            {
                WriteJson(context.Response, 200, new { ok = false, error = "缺少备份文件名" });
                return;
            }

            bool online = RunOnMainThread(
                () => (Program.ActiveServer?.ActivePeerCount ?? 0) > 0, 10000);
            if (online)
            {
                WriteJson(context.Response, 200,
                    new { ok = false, error = "有玩家在线时不能恢复备份，请先让玩家离开", message = "", folder = "" });
                return;
            }

            try
            {
                // Extraction is pure file I/O and no longer blocks the simulation loop.
                string? folder = BackupManager.RestoreToNewWorld(name, out string message);
                if (folder == null)
                {
                    WriteJson(context.Response, 200, new { ok = false, error = "", message, folder = "" });
                    return;
                }

                string folderName = System.IO.Path.GetFileName(folder);
                RunOnMainThread<object?>(() =>
                {
                    ServerConfig.Current.Paths.NextWorldSave = folderName;
                    ConfigLoader.MarkEdited("Paths.NextWorldSave");
                    ConfigLoader.Save();
                    return null;
                }, 20000);

                WriteJson(context.Response, 200, new
                {
                    ok = true,
                    error = "",
                    message = $"已恢复到 {folderName}，重启后自动载入",
                    folder = folder
                });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message, message = "", folder = "" });
            }
        }

        private static void HandleBackupDownload(HttpListenerContext context)
        {
            string name = context.Request.QueryString["name"] ?? "";
            string? path = BackupManager.ResolveBackupFile(name);
            if (path == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "找不到备份文件" });
                return;
            }

            try
            {
                var info = new FileInfo(path);
                string safeName = new string(info.Name.Where(ch => ch >= 32 && ch != '"' && ch != '\\').ToArray());

                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/zip";
                context.Response.AddHeader("Content-Disposition", $"attachment; filename=\"{safeName}\"");
                context.Response.ContentLength64 = info.Length;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                    HttpDownloader.CopyStream(stream, context.Response.OutputStream);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                try { WriteJson(context.Response, 500, new { ok = false, error = ex.Message }); } catch { }
            }
        }

        private static void HandleBackupUpload(HttpListenerContext context)
        {
            string rawName = context.Request.Headers["X-File-Name"]
                             ?? context.Request.QueryString["name"]
                             ?? "";
            string name = Path.GetFileName(Uri.UnescapeDataString(rawName)).Trim();
            if (name.Length == 0 || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(context.Response, 200, new { ok = false, message = "只接受 .zip 备份文件" });
                return;
            }

            const long maxBytes = 512L * 1024 * 1024;
            if (context.Request.ContentLength64 > maxBytes)
            {
                WriteJson(context.Response, 413, new { ok = false, message = "备份文件超过 512MB" });
                return;
            }

            string root = BackupManager.ResolveBackupRoot();
            Directory.CreateDirectory(root);
            string tempPath = Path.Combine(root, ".upload-" + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                long total = HttpDownloader.CopyToFile(
                    context.Request.InputStream, tempPath, maxBytes, "备份文件超过 512MB");

                if (total == 0)
                {
                    WriteJson(context.Response, 200, new { ok = false, message = "上传内容为空" });
                    return;
                }

                if (!BackupManager.Verify(Path.GetFileName(tempPath), out string verifyMessage))
                {
                    WriteJson(context.Response, 200, new { ok = false, message = verifyMessage });
                    return;
                }

                string target = Path.Combine(root, name);
                if (File.Exists(target))
                {
                    string stem = Path.GetFileNameWithoutExtension(name);
                    target = Path.Combine(root, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
                }

                File.Move(tempPath, target);
                WriteJson(context.Response, 200, new
                {
                    ok = true,
                    name = Path.GetFileName(target),
                    message = $"已上传：{Path.GetFileName(target)}"
                });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, message = $"上传失败：{ex.Message}" });
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        // ------------------------------------------------------------------ storage

        private static void HandleStorage(HttpListenerContext context)
        {
            var folders = StorageInspector.Snapshot();
            var items = new List<object>();
            foreach (StorageInspector.FolderUsage folder in folders)
            {
                items.Add(new
                {
                    name = folder.Name,
                    path = folder.Path,
                    bytes = folder.Bytes,
                    sizeText = StorageInspector.Format(folder.Bytes),
                    files = folder.Files,
                    exists = folder.Exists
                });
            }

            WriteJson(context.Response, 200, new
            {
                ok = true,
                freeBytes = StorageInspector.FreeBytes(),
                freeText = StorageInspector.Format(StorageInspector.FreeBytes()),
                folders = items
            });
        }

        private static void HandleStorageCleanup(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string target = GetString(body, "target").ToLowerInvariant();
            int days = GetInt(body, "days");
            if (days <= 0)
                days = 30;

            var messages = new List<string>();
            long freed = 0;

            if (target is "logs" or "all")
            {
                var result = StorageInspector.CleanupLogs(days);
                messages.Add(result.Message);
                freed += result.Freed;
            }

            if (target is "backups" or "all")
            {
                var result = StorageInspector.CleanupBackups(days);
                messages.Add(result.Message);
                freed += result.Freed;
            }

            if (target is not ("logs" or "backups" or "all"))
            {
                WriteJson(context.Response, 200, new { ok = false, message = "未知清理目标" });
                return;
            }

            WriteJson(context.Response, 200, new
            {
                ok = true,
                freedBytes = freed,
                freedText = StorageInspector.Format(freed),
                message = string.Join(" ", messages)
            });
        }

        // ------------------------------------------------------------------ saves

        private static void HandleSavesList(HttpListenerContext context)
        {
            ServerConfig.PathsSection paths = ServerConfig.Current.Paths;
            string active = SaveManager.ActiveWorldFolder ?? "";
            string selected = paths.WorldSave ?? "";
            string next = paths.NextWorldSave ?? "";

            var items = SaveSelection.ListSaves()
                .Select(save => new
                {
                    folder = save.FolderName,
                    farm = save.FarmName,
                    host = save.HostName,
                    calendar = save.Calendar,
                    savedLocal = save.WrittenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    sizeBytes = save.SizeBytes,
                    active = string.Equals(save.FolderName, active, StringComparison.OrdinalIgnoreCase),
                    selected = string.Equals(save.FolderName, selected, StringComparison.OrdinalIgnoreCase),
                    next = string.Equals(save.FolderName, next, StringComparison.OrdinalIgnoreCase)
                })
                .ToArray();

            WriteJson(context.Response, 200, new
            {
                ok = true,
                root = paths.ResolveSavesRoot(),
                active,
                selected,
                next,
                saves = items
            });
        }

        private static void HandleSavesAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string name = GetString(body, "name").Trim();
            bool confirm = GetBool(body, "confirm");

            if (name.Length == 0 && !action.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(context.Response, 200, new { ok = false, error = "缺少世界名" });
                return;
            }

            try
            {
                switch (action)
                {
                    case "clear":
                    {
                        object cleared = RunOnMainThread(() =>
                        {
                            ServerConfig.Current.Paths.NextWorldSave = "";
                            ConfigLoader.MarkEdited("Paths.NextWorldSave");
                            bool saved = ConfigLoader.Save();
                            return saved
                                ? new { ok = true, error = "", message = "已取消下次启动排队" }
                                : new { ok = false, error = "写入配置失败，详见日志", message = "" };
                        }, 20000);
                        WriteJson(context.Response, 200, cleared);
                        return;
                    }

                    case "use":
                    {
                        object result = RunOnMainThread(() =>
                        {
                            SaveSelection.SaveInfo? match = SaveSelection.ListSaves()
                                .FirstOrDefault(save => string.Equals(save.FolderName, name, StringComparison.OrdinalIgnoreCase));
                            if (match == null)
                                return new { ok = false, error = $"找不到世界 '{name}'", message = "" };

                            if (string.Equals(match.FolderName, SaveManager.ActiveWorldFolder, StringComparison.OrdinalIgnoreCase))
                                return new { ok = false, error = "该世界正在运行，无需切换", message = "" };

                            ServerConfig.Current.Paths.NextWorldSave = match.FolderName;
                            ConfigLoader.MarkEdited("Paths.NextWorldSave");
                            bool saved = ConfigLoader.Save();
                            return saved
                                ? new { ok = true, error = "", message = $"已设为下次启动：{match.FolderName}" }
                                : new { ok = false, error = "写入配置失败，详见日志", message = "" };
                        }, 20000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "rename":
                    case "copy":
                    {
                        string newName = GetString(body, "newName").Trim();
                        object result = RunOnMainThread(() =>
                        {
                            SaveSelection.SaveInfo? save = SaveSelection.ListSaves()
                                .FirstOrDefault(candidate => string.Equals(candidate.FolderName, name, StringComparison.OrdinalIgnoreCase));
                            if (save == null)
                                return new { ok = false, error = $"找不到世界 '{name}'", message = "" };

                            if (string.Equals(save.FolderName, SaveManager.ActiveWorldFolder, StringComparison.OrdinalIgnoreCase))
                                return new { ok = false, error = "当前正在运行的世界不能重命名或复制", message = "" };

                            string root = Path.GetFullPath(ServerConfig.Current.Paths.ResolveSavesRoot());
                            string sourceDir = Path.GetFullPath(Path.Combine(root, save.FolderName));

                            string targetName;
                            bool rename = action == "rename";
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
                            try
                            {
                                if (rename)
                                    Directory.Move(sourceDir, targetDir);
                                else
                                    CopyDirectory(sourceDir, targetDir);

                                string newInner = Path.Combine(targetDir, targetName);
                                string movedInner = Path.Combine(targetDir, save.FolderName);
                                if (File.Exists(movedInner))
                                    File.Move(movedInner, newInner, overwrite: true);
                                else if (File.Exists(movedInner + ".xml"))
                                    File.Move(movedInner + ".xml", newInner + ".xml", overwrite: true);

                                if (rename)
                                {
                                    bool changed = false;
                                    if (string.Equals(ServerConfig.Current.Paths.WorldSave, save.FolderName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        ServerConfig.Current.Paths.WorldSave = targetName;
                                        ConfigLoader.MarkEdited("Paths.WorldSave");
                                        changed = true;
                                    }
                                    if (string.Equals(ServerConfig.Current.Paths.NextWorldSave, save.FolderName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        ServerConfig.Current.Paths.NextWorldSave = targetName;
                                        ConfigLoader.MarkEdited("Paths.NextWorldSave");
                                        changed = true;
                                    }
                                    if (changed)
                                        ConfigLoader.Save();
                                }

                                return new
                                {
                                    ok = true,
                                    error = "",
                                    message = rename ? $"已重命名为 '{targetName}'" : $"已复制为 '{targetName}'"
                                };
                            }
                            catch (Exception ex)
                            {
                                return new { ok = false, error = $"操作失败：{ex.Message}", message = "" };
                            }
                        }, 60000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "new":
                    {
                        string farmName = GetString(body, "farmName").Trim();
                        int farmType = GetInt(body, "farmType");
                        string seedText = GetString(body, "seed").Trim();

                        object result = RunOnMainThread(() =>
                        {
                            if (farmName.Length > 0)
                                ServerConfig.Current.World.FarmName = farmName;
                            if (farmType >= 0 && farmType <= 7)
                                ServerConfig.Current.World.FarmType = farmType;
                            if (ulong.TryParse(seedText, out ulong seed))
                                ServerConfig.Current.World.Seed = seed;

                            ServerConfig.Current.Paths.NextWorldSave = SaveSelection.NewWorldChoice;
                            ConfigLoader.MarkEdited("Paths.NextWorldSave");
                            bool saved = ConfigLoader.Save();
                            return saved
                                ? new { ok = true, error = "", message = "已排队新建世界，重启服务器后创建并载入。" }
                                : new { ok = false, error = "写入配置失败，详见日志", message = "" };
                        }, 20000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "delete":
                    {
                        if (!confirm)
                        {
                            WriteJson(context.Response, 200,
                                new { ok = false, error = "删除会永久移除存档，请再次确认", message = "" });
                            return;
                        }

                        object result = RunOnMainThread(() =>
                        {
                            SaveSelection.SaveInfo? save = SaveSelection.ListSaves()
                                .FirstOrDefault(candidate => string.Equals(candidate.FolderName, name, StringComparison.OrdinalIgnoreCase));
                            if (save == null)
                                return new { ok = false, error = $"找不到世界 '{name}'", message = "" };

                            if (string.Equals(save.FolderName, SaveManager.ActiveWorldFolder, StringComparison.OrdinalIgnoreCase))
                                return new { ok = false, error = "当前正在运行的世界不能删除", message = "" };

                            string root = Path.GetFullPath(ServerConfig.Current.Paths.ResolveSavesRoot());
                            string directory = Path.GetFullPath(Path.Combine(root, save.FolderName));
                            string rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                                + Path.DirectorySeparatorChar;
                            if (!directory.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                                return new { ok = false, error = "世界路径无效", message = "" };

                            try
                            {
                                Directory.Delete(directory, recursive: true);
                                if (string.Equals(ServerConfig.Current.Paths.NextWorldSave, save.FolderName, StringComparison.OrdinalIgnoreCase))
                                {
                                    ServerConfig.Current.Paths.NextWorldSave = "";
                                    ConfigLoader.MarkEdited("Paths.NextWorldSave");
                                    ConfigLoader.Save();
                                }
                                return new { ok = true, error = "", message = $"已删除世界 '{save.FolderName}'" };
                            }
                            catch (Exception ex)
                            {
                                return new { ok = false, error = $"删除失败：{ex.Message}", message = "" };
                            }
                        }, 60000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    default:
                        WriteJson(context.Response, 200, new { ok = false, error = "未知操作" });
                        return;
                }
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, error = "操作超时" });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        // ------------------------------------------------------------------ frp

        private static object BuildFrp()
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            string executable = FrpManager.ResolveExecutable();
            string configPath = FrpManager.ResolveConfigPath();
            int localPort = config.LocalPort > 0 ? config.LocalPort : ServerConfig.Current.Network.Port;

            return new
            {
                ok = true,
                enabled = config.Enabled,
                state = FrpManager.State.ToString(),
                pid = FrpManager.ProcessId,
                lastError = FrpManager.LastError,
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
                loopback = FrpManager.AllPeersLoopback(Program.ActiveServer),
                sakuraMode = FrpManager.IsSakuraMode,
                sakuraAccessKeySet = FrpManager.SakuraAccessKeySet,
                sakuraTunnelId = config.SakuraTunnelId,
                sakuraAddress = FrpManager.SakuraAddress,
                domainAddress = FrpManager.DomainAddress,
                recentOutput = FrpManager.RecentOutput,
                statusText = FrpManager.StatusText(Program.ActiveServer),
                doctorText = FrpManager.DoctorText(Program.ActiveServer)
            };
        }

        private static void HandleFrpSakura(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            bool hasKey = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("accessKey", out _);
            string accessKey = GetString(body, "accessKey");
            bool hasTunnel = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("tunnelId", out _);
            int tunnelId = GetInt(body, "tunnelId");
            bool clearKey = GetBool(body, "clearKey");

            var result = RunOnMainThread(() =>
            {
                ServerConfig.FrpSection config = ServerConfig.Current.Frp;

                bool keyEdited = false;
                if (clearKey)
                {
                    config.SakuraAccessKey = "";
                    keyEdited = true;
                }
                else if (hasKey && accessKey.Trim().Length > 0)
                {
                    config.SakuraAccessKey = accessKey.Trim();
                    keyEdited = true;
                }

                if (hasTunnel)
                    config.SakuraTunnelId = Math.Max(0, tunnelId);

                if (FrpManager.IsSakuraMode)
                    config.Enabled = true;

                if (keyEdited)
                    ConfigLoader.MarkEdited("Frp.SakuraAccessKey");
                ConfigLoader.Save();
                return new
                {
                    ok = true,
                    message = "樱花直连设置已保存",
                    sakuraMode = FrpManager.IsSakuraMode,
                    sakuraAccessKeySet = FrpManager.SakuraAccessKeySet,
                    sakuraTunnelId = config.SakuraTunnelId
                };
            }, 20000);

            WriteJson(context.Response, 200, result);
        }

        private static void HandleFrpAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            bool force = GetBool(body, "force");

            try
            {
                switch (action)
                {
                    case "start":
                        WriteJson(context.Response, 200, new { ok = FrpManager.Start(out string startMessage), message = startMessage });
                        return;

                    case "stop":
                        WriteJson(context.Response, 200, new { ok = FrpManager.Stop(out string stopMessage), message = stopMessage });
                        return;

                    case "restart":
                        WriteJson(context.Response, 200, new { ok = FrpManager.Restart(out string restartMessage), message = restartMessage });
                        return;

                    case "download":
                    {
                        string? path = FrpDownloader.Download(force, out string downloadMessage);
                        WriteJson(context.Response, 200, new { ok = path != null, message = downloadMessage });
                        return;
                    }

                    case "configsave":
                    {
                        string configPath = FrpManager.ResolveConfigPath();
                        string? directory = Path.GetDirectoryName(configPath);
                        if (!string.IsNullOrEmpty(directory))
                            Directory.CreateDirectory(directory);
                        if (File.Exists(configPath))
                        {
                            WriteJson(context.Response, 200, new { ok = false, error = $"配置文件已存在：{configPath}" });
                            return;
                        }
                        File.WriteAllText(configPath, FrpManager.BuildTemplate());
                        WriteJson(context.Response, 200, new { ok = true, message = $"已生成模板：{configPath}" });
                        return;
                    }

                    case "doctor":
                        WriteJson(context.Response, 200, new
                        {
                            ok = true,
                            text = FrpManager.DoctorText(Program.ActiveServer)
                        });
                        return;

                    default:
                        WriteJson(context.Response, 200, new { ok = false, error = "未知操作" });
                        return;
                }
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        // ------------------------------------------------------------------ sakura panel

        private static void HandleSakuraPanel(HttpListenerContext context)
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            string key = config.SakuraAccessKey ?? "";
            if (string.IsNullOrWhiteSpace(key))
            {
                WriteJson(context.Response, 200,
                    new { ok = false, error = "请先在上方填写并保存访问密钥。" });
                return;
            }

            // Fetch account, nodes and tunnels in parallel; each request has a 15s timeout.
            Task<SakuraApi.Result<SakuraApi.UserInfo>> userTask =
                Task.Run(() => SakuraApi.GetUser(key));
            Task<SakuraApi.Result<List<SakuraApi.NodeInfo>>> nodesTask =
                Task.Run(() => SakuraApi.GetNodes(key));
            Task<SakuraApi.Result<List<SakuraApi.TunnelInfo>>> tunnelsTask =
                Task.Run(() => SakuraApi.GetTunnels(key));
            Task.WaitAll(userTask, nodesTask, tunnelsTask);

            SakuraApi.Result<SakuraApi.UserInfo> user = userTask.Result;
            if (!user.Ok)
            {
                WriteJson(context.Response, 200, new { ok = false, error = user.Error });
                return;
            }

            SakuraApi.Result<List<SakuraApi.NodeInfo>> nodes = nodesTask.Result;
            SakuraApi.Result<List<SakuraApi.TunnelInfo>> tunnels = tunnelsTask.Result;

            List<SakuraApi.NodeInfo> nodeList = nodes.Ok ? nodes.Value! : new List<SakuraApi.NodeInfo>();

            var nodeItems = new List<object>();
            foreach (SakuraApi.NodeInfo node in nodeList)
            {
                nodeItems.Add(new
                {
                    id = node.Id,
                    name = node.Name,
                    host = node.Host,
                    description = node.Description,
                    allowsCreate = node.AllowsCreate,
                    allowsUdp = node.AllowsUdp,
                    offline = node.IsOffline,
                    usable = node.Usable
                });
            }

            var tunnelItems = new List<object>();
            if (tunnels.Ok)
            {
                foreach (SakuraApi.TunnelInfo tunnel in tunnels.Value!)
                {
                    tunnelItems.Add(new
                    {
                        id = tunnel.Id,
                        name = tunnel.Name,
                        type = tunnel.Type,
                        nodeId = tunnel.NodeId,
                        localIp = tunnel.LocalIp,
                        localPort = tunnel.LocalPort,
                        remote = tunnel.Remote,
                        online = tunnel.Online,
                        status = tunnel.Status,
                        statusReason = tunnel.StatusReason,
                        address = SakuraApi.BuildAddress(tunnel, nodeList)
                    });
                }
            }

            SakuraApi.UserInfo info = user.Value!;
            WriteJson(context.Response, 200, new
            {
                ok = true,
                user = new
                {
                    name = info.Name,
                    speed = info.Speed,
                    tunnelLimit = info.TunnelLimit,
                    realName = info.RealName,
                    banReason = info.BanReason
                },
                traffic = new
                {
                    used = info.TrafficUsed,
                    usedText = SakuraApi.FormatTraffic(info.TrafficUsed),
                    remaining = info.TrafficRemaining,
                    remainingText = SakuraApi.FormatTraffic(info.TrafficRemaining)
                },
                nodesError = nodes.Ok ? "" : nodes.Error,
                tunnelsError = tunnels.Ok ? "" : tunnels.Error,
                nodes = nodeItems,
                tunnels = tunnelItems,
                localPortDefault = config.LocalPort > 0 ? config.LocalPort : ServerConfig.Current.Network.Port,
                sakuraTunnelId = config.SakuraTunnelId
            });
        }

        private static void HandleSakuraCreate(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name").Trim();
            string type = GetString(body, "type").Trim();
            int nodeId = GetInt(body, "node");
            int localPort = GetInt(body, "localPort");
            if (localPort <= 0)
                localPort = ServerConfig.Current.Network.Port;

            string key = ServerConfig.Current.Frp.SakuraAccessKey ?? "";
            SakuraApi.Result<SakuraApi.TunnelInfo> result =
                SakuraApi.CreateTunnel(key, name, type, nodeId, localPort);

            object? tunnelPayload = null;
            if (result.Ok)
            {
                SakuraApi.TunnelInfo tunnel = result.Value!;
                tunnelPayload = new
                {
                    id = tunnel.Id,
                    name = tunnel.Name,
                    type = tunnel.Type,
                    nodeId = tunnel.NodeId,
                    localPort = tunnel.LocalPort,
                    remote = tunnel.Remote
                };
            }

            WriteJson(context.Response, 200, new
            {
                ok = result.Ok,
                error = result.Error,
                message = result.Ok ? "隧道已创建，可在下方列表中点击「使用」" : "",
                tunnel = tunnelPayload
            });
        }

        // ------------------------------------------------------------------ plugins

        /// <summary>Find an installed SMAPI mod by its folder name under <c>mods/</c>.</summary>
        private static SmapiModInfo? FindSmapiModByFolder(string folder)
        {
            folder = (folder ?? "").Trim();
            if (folder.Length == 0)
                return null;

            return SmapiModManager.Snapshot().FirstOrDefault(mod =>
                string.Equals(mod.Folder, folder, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Read one SMAPI mod's <c>config.json</c> for the WebUI editor.</summary>
        private static void HandleModConfigGet(HttpListenerContext context)
        {
            string folder = context.Request.QueryString["folder"] ?? "";
            SmapiModInfo? mod = FindSmapiModByFolder(folder);
            if (mod == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "找不到 mod" });
                return;
            }

            string path = Path.Combine(mod.DirectoryPath, "config.json");
            bool exists = File.Exists(path);
            string json = "";
            try
            {
                if (exists)
                    json = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
                return;
            }

            WriteJson(context.Response, 200, new
            {
                ok = true,
                name = mod.Name,
                folder = mod.Folder,
                path,
                exists,
                json = exists ? json : "{\n  \n}"
            });
        }

        /// <summary>Validate and save one SMAPI mod's <c>config.json</c>; takes effect after a restart.</summary>
        private static void HandleModConfigSet(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string folder = GetString(body, "folder");
            string json = GetString(body, "json");
            SmapiModInfo? mod = FindSmapiModByFolder(folder);
            if (mod == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "找不到 mod" });
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                WriteJson(context.Response, 200, new { ok = false, error = "配置内容不能为空" });
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, error = $"JSON 格式错误：{ex.Message}" });
                return;
            }

            try
            {
                string path = Path.Combine(mod.DirectoryPath, "config.json");
                string temp = path + ".tmp";
                File.WriteAllText(temp, json);
                if (File.Exists(path))
                    File.Replace(temp, path, null, ignoreMetadataErrors: true);
                else
                    File.Move(temp, path);

                SmapiModMarket.MarkRestartPending();
                WriteJson(context.Response, 200, new
                {
                    ok = true,
                    message = "配置已保存，重启服务端后生效"
                });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
            }
        }

        /// <summary>SMAPI mod list, dependency edges and host counters for the WebUI mods page.</summary>
        private static void HandleModsList(HttpListenerContext context)
        {
            SmapiHostStatistics stats = SmapiModHost.GetStatistics();
            ModMarketStatus marketStatus = SmapiModMarket.GetStatus();

            var mods = SmapiModManager.Snapshot()
                .Select(mod =>
                {
                    InstalledMarketMod? market = SmapiModMarket.ReadInstallInfo(mod.DirectoryPath);
                    ModMarketUpdate? update = market == null
                        ? null
                        : marketStatus.Updates.FirstOrDefault(candidate =>
                            string.Equals(candidate.Source, market.Source, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(candidate.ModId, market.ModId, StringComparison.OrdinalIgnoreCase));

                    return new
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
                        commands = mod.Commands,
                        hasConfig = mod.HasConfig,
                        configPath = mod.ConfigPath,
                        market = market == null
                            ? null
                            : new { source = market.Source, modId = market.ModId, fileId = market.FileId },
                        latestVersion = update?.LatestVersion ?? "",
                        updateAvailable = update != null,
                        dependencies = mod.Dependencies.Select(dependency => new
                        {
                            id = dependency.UniqueId,
                            minimumVersion = dependency.MinimumVersion,
                            required = dependency.IsRequired,
                            providerVersion = dependency.ProviderVersion,
                            satisfied = dependency.Satisfied,
                            problem = dependency.Problem
                        }).ToArray()
                    };
                })
                .ToArray();

            WriteJson(context.Response, 200, new
            {
                ok = true,
                enabled = stats.Enabled,
                started = stats.Started,
                root = stats.ModsRoot,
                uptimeSeconds = (long)stats.Uptime.TotalSeconds,
                totals = new
                {
                    total = stats.Total,
                    loaded = stats.Loaded,
                    disabled = stats.Disabled,
                    failed = stats.Failed,
                    contentPacks = stats.ContentPacks,
                    commands = stats.Commands,
                    updates = marketStatus.Updates.Count
                },
                market = new
                {
                    enabled = marketStatus.Enabled,
                    busy = marketStatus.Busy,
                    nexusConfigured = marketStatus.NexusConfigured,
                    curseForgeConfigured = marketStatus.CurseForgeConfigured,
                    nexusBuiltIn = marketStatus.NexusKeyBuiltIn,
                    curseForgeBuiltIn = marketStatus.CurseForgeKeyBuiltIn,
                    updateCheckHours = marketStatus.UpdateCheckHours,
                    lastCheckSummary = marketStatus.LastCheckSummary,
                    restartPending = SmapiModMarket.RestartPending,
                    catalog = SmapiForgeCatalog.Describe(),
                    catalogCount = SmapiForgeCatalog.Count,
                    catalogSyncing = SmapiForgeCatalog.Syncing,
                    nexusCatalog = SmapiNexusCatalog.Describe(),
                    nexusCatalogCount = SmapiNexusCatalog.Count,
                    nexusCatalogSyncing = SmapiNexusCatalog.Syncing
                },
                events = new
                {
                    ticks = stats.Ticks,
                    seconds = stats.Seconds,
                    gameLaunched = stats.GameLaunched,
                    saveLoaded = stats.SaveLoaded,
                    dayStarted = stats.DayStarted,
                    timeChanged = stats.TimeChanged,
                    dayEnding = stats.DayEnding,
                    saving = stats.Saving,
                    saved = stats.Saved,
                    peerConnected = stats.PeerConnected,
                    peerDisconnected = stats.PeerDisconnected,
                    warped = stats.Warped,
                    inventoryChanged = stats.InventoryChanged,
                    levelChanged = stats.LevelChanged
                },
                mods
            });
        }

        private static void HandleModMarketStatus(HttpListenerContext context)
        {
            ModMarketStatus status = SmapiModMarket.GetStatus();
            bool nexusBrowserAvailable = NexusWebBrowser.IsRuntimeAvailable(out string nexusBrowserVersion);
            WriteJson(context.Response, 200, new
            {
                ok = true,
                enabled = status.Enabled,
                busy = status.Busy,
                stage = status.Stage,
                percent = status.Percent,
                message = status.Message,
                root = status.Root,
                restartPending = SmapiModMarket.RestartPending,
                sources = new
                {
                    nexus = status.NexusConfigured,
                    curseForge = status.CurseForgeConfigured,
                    nexusBuiltIn = status.NexusKeyBuiltIn,
                    curseForgeBuiltIn = status.CurseForgeKeyBuiltIn
                },
                nexusBrowser = new
                {
                    available = nexusBrowserAvailable,
                    version = nexusBrowserVersion,
                    open = NexusWebBrowser.Instance.IsWindowOpen
                },
                updateCheckHours = status.UpdateCheckHours,
                lastCheckUtc = status.LastCheckUtc,
                lastCheckSummary = status.LastCheckSummary,
                catalog = new
                {
                    count = SmapiForgeCatalog.Count,
                    syncing = SmapiForgeCatalog.Syncing,
                    percent = SmapiForgeCatalog.StagePercent,
                    syncedAtUtc = SmapiForgeCatalog.SyncedAtUtc,
                    error = SmapiForgeCatalog.LastError,
                    pending = SmapiForgeCatalog.PendingFirstSync,
                    autoSyncHours = SmapiForgeCatalog.AutoSyncHours,
                    summary = SmapiForgeCatalog.Describe(),
                    line = SmapiModMarket.Config.CatalogSource,
                    source = SmapiForgeCatalog.Source,
                    sourceUrl = SmapiForgeCatalog.SourceUrl,
                    githubUrl = SmapiModMarket.Config.CatalogGithubUrl,
                    giteeUrl = SmapiModMarket.Config.CatalogGiteeUrl,
                    giteeConfigured = (SmapiModMarket.Config.CatalogGiteeUrl ?? "").Length > 0,
                    nexus = new
                    {
                        count = SmapiNexusCatalog.Count,
                        syncing = SmapiNexusCatalog.Syncing,
                        percent = SmapiNexusCatalog.StagePercent,
                        syncedAtUtc = SmapiNexusCatalog.SyncedAtUtc,
                        error = SmapiNexusCatalog.LastError,
                        pending = SmapiNexusCatalog.PendingFirstSync,
                        autoSyncHours = SmapiNexusCatalog.AutoSyncHours,
                        summary = SmapiNexusCatalog.Describe(),
                        source = SmapiNexusCatalog.Source,
                        sourceUrl = SmapiNexusCatalog.SourceUrl,
                        githubUrl = SmapiModMarket.Config.NexusCatalogGithubUrl,
                        giteeUrl = SmapiModMarket.Config.NexusCatalogGiteeUrl,
                        giteeConfigured = (SmapiModMarket.Config.NexusCatalogGiteeUrl ?? "").Length > 0
                    }
                },
                updates = status.Updates.Select(update => new
                {
                    source = update.Source,
                    modId = update.ModId,
                    name = update.Name,
                    folder = update.Folder,
                    installedVersion = update.InstalledVersion,
                    latestVersion = update.LatestVersion,
                    fileId = update.FileId,
                    pageUrl = update.PageUrl
                }).ToArray()
            });
        }

        private static void HandleModEnabled(HttpListenerContext context, bool enable)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string id = GetString(body, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                WriteJson(context.Response, 400, new { ok = false, message = "缺少 id。" });
                return;
            }

            try
            {
                string message = SmapiModManager.SetEnabled(id, enable);
                WriteJson(context.Response, 200, new { ok = true, message, restartPending = SmapiModMarket.RestartPending });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 400, new { ok = false, message = ex.Message });
            }
        }

        private static void HandleModMarketSync(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string requested = GetString(body, "source");
            if (!string.IsNullOrWhiteSpace(requested))
            {
                string? saveError = SmapiModMarket.SaveCatalogSource(requested);
                if (saveError != null)
                {
                    WriteJson(context.Response, 500, new { ok = false, message = saveError, summary = SmapiForgeCatalog.Describe() });
                    return;
                }
            }

            bool forgeStarted = SmapiForgeCatalog.StartSync();
            bool nexusStarted = SmapiNexusCatalog.StartSync();
            bool started = forgeStarted || nexusStarted;
            string message;
            if (started)
                message = "已开始同步 Forge / Nexus 目录，完成后列表会自动刷新。";
            else if (SmapiForgeCatalog.Syncing || SmapiNexusCatalog.Syncing)
                message = "目录正在同步中。";
            else if (SmapiForgeCatalog.LastError.Length > 0)
                message = SmapiForgeCatalog.LastError;
            else
                message = "同步未能启动。";
            WriteJson(context.Response, started ? 202 : 400, new
            {
                ok = started,
                message,
                summary = SmapiForgeCatalog.Describe(),
                nexusSummary = SmapiNexusCatalog.Describe()
            });
        }

        private static void HandleModMarketSearch(HttpListenerContext context)
        {
            string query = context.Request.QueryString["q"] ?? "";
            string source = context.Request.QueryString["source"] ?? "";
            string sort = context.Request.QueryString["sort"] ?? "popular";
            string only = context.Request.QueryString["only"] ?? "all";
            int pageSize = (int)Math.Clamp(
                ParseLong(context.Request.QueryString["pageSize"] ?? context.Request.QueryString["limit"], 12), 1, 50);
            int page = (int)Math.Clamp(ParseLong(context.Request.QueryString["page"], 1), 1, 9999);

            IReadOnlyList<ModMarketEntry> entries = SmapiModMarket.Search(query, source, page, pageSize, sort, only, out int total, out IReadOnlyList<string> errors);
            List<InstalledMarketMod> installed = SmapiModMarket.GetInstalledMarketMods();

            var results = entries.Select(entry =>
            {
                InstalledMarketMod? installedMod = installed.FirstOrDefault(item =>
                    string.Equals(item.Source, entry.Source, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(item.ModId, entry.ModId, StringComparison.OrdinalIgnoreCase));

                bool updateAvailable = installedMod != null &&
                                       PluginVersion.Compare(entry.Version, installedMod.InstalledVersion) > 0;

                return new
                {
                    source = entry.Source,
                    modId = entry.ModId,
                    name = entry.Name,
                    author = entry.Author,
                    summary = entry.Summary,
                    version = entry.Version,
                    pageUrl = entry.PageUrl,
                    imageUrl = entry.ImageUrl,
                    fileId = entry.FileId,
                    downloads = entry.Downloads,
                    updatedAt = entry.UpdatedAt,
                    installed = installedMod != null,
                    installedVersion = installedMod?.InstalledVersion ?? "",
                    updateAvailable,
                    requiresKey = entry.Source == "Nexus" && SmapiModMarket.NexusApiKey.Length == 0
                };
            }).ToArray();

            WriteJson(context.Response, 200, new
            {
                ok = true,
                results,
                errors,
                page,
                pageSize,
                total,
                sort = SmapiModMarket.NormalizeSort(sort),
                only = SmapiModMarket.NormalizeOnly(only),
                hasMore = (long)page * pageSize < total,
                restartPending = SmapiModMarket.RestartPending
            });
        }

        private static void HandleModMarketInstall(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string source = GetString(body, "source");
            string modId = GetString(body, "modId");
            string fileId = GetString(body, "fileId");

            try
            {
                bool started = SmapiModMarket.StartInstall(source, modId, fileId, out string message);
                WriteJson(context.Response, started ? 202 : 400, new { ok = started, message });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        private static void HandleModMarketInstallNxm(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string nxm = GetString(body, "nxm");
            if (string.IsNullOrWhiteSpace(nxm))
                nxm = GetString(body, "url");

            try
            {
                bool started = SmapiModMarket.StartInstallNxm(nxm, out string message);
                WriteJson(context.Response, started ? 202 : 400, new { ok = started, message });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        private static void HandleEditorFiles(HttpListenerContext context)
        {
            List<string> files = TextEditorLauncher.ListEditableFiles(InstanceContext.Root);
            WriteJson(context.Response, 200, new { ok = true, files, defaultPath = "config.json" });
        }

        private static void HandleEditorOpen(HttpListenerContext context)
        {
            if (!IsPost(context.Request))
            {
                WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                return;
            }

            JsonElement body = ReadJsonBody(context.Request);
            string path = GetString(body, "path");
            if (string.IsNullOrWhiteSpace(path))
                path = GetString(body, "file");

            bool ok = TextEditorLauncher.OpenGui(InstanceContext.Root, path, out string message);
            WriteJson(context.Response, 200, new { ok, message, editor = "textm" });
        }

        private static void HandleModMarketInstallUrl(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string url = GetString(body, "url");
            if (string.IsNullOrWhiteSpace(url))
                url = GetString(body, "directUrl");

            try
            {
                bool started = SmapiModMarket.StartInstallUrl(url, out string message);
                WriteJson(context.Response, started ? 202 : 400, new { ok = started, message });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        private static void HandleModMarketNexusBrowser(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").Trim().ToLowerInvariant();
            string modId = GetString(body, "modId").Trim();

            bool available = NexusWebBrowser.IsRuntimeAvailable(out string runtimeVersion);
            if (!available)
            {
                WriteJson(context.Response, 200, new
                {
                    ok = false,
                    available = false,
                    runtimeVersion = "",
                    open = false,
                    message = "未检测到 Microsoft Edge WebView2 Runtime：请先安装 WebView2 Runtime（Windows 10/11 通常已自带；Server Core 需单独安装），或继续使用 NXM / 签名直链安装。"
                });
                return;
            }

            if (action is "close" or "hide")
            {
                NexusWebBrowser.Instance.CloseWindow();
                WriteJson(context.Response, 200, new
                {
                    ok = true,
                    available = true,
                    runtimeVersion,
                    open = false,
                    message = "已关闭 Nexus 浏览器窗口。"
                });
                return;
            }

            if (action.Length == 0 || action is "open" or "show")
            {
                try
                {
                    string url = NexusWebBrowser.Instance
                        .OpenLoginWindowAsync(modId.Length > 0 ? modId : null, null)
                        .GetAwaiter()
                        .GetResult();
                    WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        available = true,
                        runtimeVersion,
                        open = true,
                        url,
                        message = "已打开 Nexus 浏览器窗口，请在窗口中登录 N 网；登录状态会保留在 data/nexus-browser。"
                    });
                }
                catch (Exception ex)
                {
                    WriteJson(context.Response, 200, new
                    {
                        ok = false,
                        available = true,
                        runtimeVersion,
                        open = NexusWebBrowser.Instance.IsWindowOpen,
                        message = ex.Message
                    });
                }
                return;
            }

            WriteJson(context.Response, 200, new
            {
                ok = false,
                available = true,
                runtimeVersion,
                open = NexusWebBrowser.Instance.IsWindowOpen,
                message = $"未知操作 '{action}'。"
            });
        }

        private static void HandleModMarketUpdate(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string id = GetString(body, "id");

            try
            {
                bool started = SmapiModMarket.StartUpdate(id, out string message);
                WriteJson(context.Response, started ? 202 : 400, new { ok = started, message });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        private static void HandleModMarketRemove(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string id = GetString(body, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                WriteJson(context.Response, 400, new { ok = false, error = "缺少 id。" });
                return;
            }

            bool removed = SmapiModMarket.RemoveMod(id, out string message);
            WriteJson(context.Response, removed ? 200 : 400, new { ok = removed, message });
        }

        private static void HandleModsTrashList(HttpListenerContext context)
        {
            string root = SmapiModMarket.ModsRoot;
            IReadOnlyList<SmapiTrashEntry> entries = string.IsNullOrWhiteSpace(root)
                ? Array.Empty<SmapiTrashEntry>()
                : SmapiModTrash.List(root, SmapiModMarket.TrashFolderName);

            WriteJson(context.Response, 200, new
            {
                ok = true,
                folder = SmapiModMarket.TrashFolderName,
                count = entries.Count,
                totalBytes = entries.Sum(entry => entry.SizeBytes),
                totalText = SmapiModTrash.FormatSize(entries.Sum(entry => entry.SizeBytes)),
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
                    sizeText = SmapiModTrash.FormatSize(entry.SizeBytes)
                })
            });
        }

        private static void HandleModsTrashAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string folder = GetString(body, "folder");
            string root = SmapiModMarket.ModsRoot;
            if (string.IsNullOrWhiteSpace(root))
            {
                WriteJson(context.Response, 400, new { ok = false, message = "SMAPI mod 目录未就绪。" });
                return;
            }

            switch (action)
            {
                case "restore":
                {
                    bool ok = SmapiModTrash.Restore(root, SmapiModMarket.TrashFolderName, folder, out string message);
                    if (ok)
                        SmapiModMarket.MarkRestartPending();
                    WriteJson(context.Response, ok ? 200 : 400, new { ok, message });
                    return;
                }

                case "delete":
                {
                    bool ok = SmapiModTrash.Delete(root, SmapiModMarket.TrashFolderName, folder, out string message);
                    WriteJson(context.Response, ok ? 200 : 400, new { ok, message });
                    return;
                }

                case "clear":
                {
                    bool ok = SmapiModTrash.Clear(root, SmapiModMarket.TrashFolderName, out string message, out int removed, out long freed);
                    WriteJson(context.Response, ok ? 200 : 400, new { ok, message, removed, freedBytes = freed });
                    return;
                }

                default:
                    WriteJson(context.Response, 400, new { ok = false, message = $"未知操作 '{action}'。" });
                    return;
            }
        }

        private static void HandleModMarketConfigGet(HttpListenerContext context)
        {
            ServerConfig.ModMarketSection config = SmapiModMarket.Config;
            WriteJson(context.Response, 200, new
            {
                ok = true,
                enabled = config.Enabled,
                nexusConfigured = SmapiModMarket.NexusApiKey.Length > 0,
                curseForgeConfigured = SmapiModMarket.CurseForgeApiKey.Length > 0,
                nexusBuiltIn = SmapiModMarket.NexusKeyFromBuild,
                curseForgeBuiltIn = SmapiModMarket.CurseForgeKeyFromBuild,
                nexusKeyHint = SmapiModMarket.NexusKeyFromBuild ? "内置" : MaskKey(config.NexusApiKey),
                curseForgeKeyHint = SmapiModMarket.CurseForgeKeyFromBuild ? "内置" : MaskKey(config.CurseForgeApiKey),
                updateCheckHours = config.UpdateCheckHours
            });
        }

        private static void HandleModMarketConfigSet(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string? nexusKey = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("nexusApiKey", out _)
                ? GetString(body, "nexusApiKey")
                : null;
            string? curseKey = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("curseForgeApiKey", out _)
                ? GetString(body, "curseForgeApiKey")
                : null;
            int hours = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("updateCheckHours", out _)
                ? (int)Math.Clamp(ParseLong(GetString(body, "updateCheckHours"), SmapiModMarket.Config.UpdateCheckHours), 0, 168)
                : -1;

            string? error = SmapiModMarket.SaveConfiguration(nexusKey, curseKey, hours);
            WriteJson(context.Response, error == null ? 200 : 500, error == null
                ? new { ok = true, message = "已保存到 config.json。" }
                : new { ok = false, error });
        }

        private static string MaskKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return "";
            string text = key.Trim();
            return text.Length <= 4 ? "••••" : "••••" + text[^4..];
        }

        private static void HandlePluginsList(HttpListenerContext context)
        {
            var plugins = PluginHost.Discovered
                .Select(item =>
                {
                    LoadedPlugin? loaded = PluginHost.Loaded
                        .FirstOrDefault(candidate => string.Equals(candidate.Name, item.Name, StringComparison.OrdinalIgnoreCase));
                    string status = item.Status == PluginStatus.Failed
                        ? "Failed"
                        : item.Status == PluginStatus.Disabled
                            ? "Disabled"
                            : loaded != null ? "Loaded" : "Disabled";
                    return new
                    {
                        name = item.Name,
                        version = item.Version,
                        package = item.PackageName,
                        author = item.Manifest?.Author ?? "",
                        description = item.Manifest?.Description ?? "",
                        sourcePath = item.SourcePath,
                        dataPath = item.DataPath,
                        status,
                        error = item.Error ?? "",
                        isBundle = item.IsBundle,
                        permissions = item.Permissions,
                        updateUrl = item.UpdateUrl ?? "",
                        commands = loaded == null
                            ? Array.Empty<string>()
                            : loaded.Commands.Select(command => command.Name).ToArray(),
                        hasConfig = !string.IsNullOrEmpty(item.DataPath) &&
                                    File.Exists(Path.Combine(item.DataPath, "config.json")),
                        hasConfigSchema = (item.Manifest?.ConfigSchema.Count ?? 0) > 0,
                        webUi = loaded?.Instance is IPluginWebUi
                    };
                })
                .ToArray();

            var totals = new
            {
                total = plugins.Length,
                loaded = plugins.Count(item => item.status == "Loaded"),
                disabled = plugins.Count(item => item.status == "Disabled"),
                failed = plugins.Count(item => item.status == "Failed")
            };

            WriteJson(context.Response, 200, new
            {
                ok = true,
                root = PluginHost.RootDirectory,
                totals,
                plugins
            });
        }

        private static void HandlePluginsAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();
            string name = GetString(body, "name").Trim();
            string value = GetString(body, "value").Trim();

            try
            {
                switch (action)
                {
                    case "reload":
                    {
                        object result = RunOnMainThread(() =>
                        {
                            if (name.Length == 0 || name.Equals("all", StringComparison.OrdinalIgnoreCase))
                            {
                                string message = PluginHost.ReloadAll(ServerConfig.Current);
                                return new { ok = true, message };
                            }

                            string? error = PluginHost.Reload(ServerConfig.Current, name);
                            return new { ok = error == null, message = error ?? $"已重载插件 '{name}'" };
                        }, 60000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "enable":
                    case "disable":
                    {
                        bool enable = action == "enable";
                        object result = RunOnMainThread(() =>
                        {
                            string? error = PluginHost.SetEnabled(ServerConfig.Current, name, enable);
                            return new
                            {
                                ok = error == null,
                                message = error ?? $"已{(enable ? "启用" : "禁用")}插件 '{name}'"
                            };
                        }, 30000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "delete":
                    {
                        object result = RunOnMainThread(() =>
                        {
                            string? error = PluginHost.Delete(ServerConfig.Current, name);
                            return new
                            {
                                ok = error == null,
                                message = error ?? $"已删除插件包 '{name}'（数据目录保留）"
                            };
                        }, 30000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "install":
                        RunPluginCommand(context, $"plugins install \"{value}\"");
                        return;

                    case "update":
                        RunPluginCommand(context, name.Length == 0 || name.Equals("all", StringComparison.OrdinalIgnoreCase)
                            ? "plugins update all"
                            : $"plugins update \"{name}\"");
                        return;

                    case "check-updates":
                        RunPluginCommand(context, "plugins check-updates");
                        return;

                    case "info":
                        RunPluginCommand(context, $"plugins info \"{name}\"");
                        return;

                    case "stats":
                        RunPluginCommand(context, name.Length > 0 ? $"plugins stats \"{name}\"" : "plugins stats");
                        return;

                    case "config":
                        RunPluginCommand(context, $"plugins config \"{name}\"");
                        return;

                    default:
                        WriteJson(context.Response, 200, new { ok = false, error = "未知操作" });
                        return;
                }
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, error = "操作超时" });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        private static void RunPluginCommand(HttpListenerContext context, string command)
        {
            var output = new BufferingOutput();
            try
            {
                RunOnMainThread<object?>(() =>
                {
                    Program.ExecuteCommand(command, CommandSource.Console, "WebUI", 0, output);
                    return null;
                }, 60000);
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, error = "命令执行超时" });
                return;
            }

            IReadOnlyList<string> lines = output.Lines;
            bool ok = !lines.Any(line => line.StartsWith("✗"));
            WriteJson(context.Response, 200, new { ok, command, output = lines });
        }

        // ------------------------------------------------------------------ plugin config / logs / upload

        private static DiscoveredPlugin? FindPlugin(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            return PluginHost.Discovered.FirstOrDefault(plugin =>
                string.Equals(plugin.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(plugin.DirectoryName, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(plugin.PackageName, name, StringComparison.OrdinalIgnoreCase));
        }

        private static void HandlePluginConfigGet(HttpListenerContext context)
        {
            string name = context.Request.QueryString["name"] ?? "";
            DiscoveredPlugin? plugin = FindPlugin(name);
            if (plugin == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "找不到插件" });
                return;
            }

            string path = Path.Combine(plugin.DataPath, "config.json");
            bool exists = File.Exists(path);
            string json = "";
            try
            {
                if (exists)
                    json = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
                return;
            }

            WriteJson(context.Response, 200, new
            {
                ok = true,
                name = plugin.Name,
                dataPath = plugin.DataPath,
                path,
                exists,
                permissions = plugin.Permissions,
                schema = (plugin.Manifest?.ConfigSchema ?? new List<PluginManifest.PluginConfigField>())
                    .Select(field => new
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
                    })
                    .ToArray(),
                json = exists ? json : "{\n  \n}"
            });
        }

        private static void HandlePluginConfigSet(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name");
            string json = GetString(body, "json");
            DiscoveredPlugin? plugin = FindPlugin(name);
            if (plugin == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "找不到插件" });
                return;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                WriteJson(context.Response, 200, new { ok = false, error = "配置内容不能为空" });
                return;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, error = $"JSON 格式错误：{ex.Message}" });
                return;
            }

            PluginManifest? manifest = plugin.Manifest ?? PluginHost.FindLoaded(plugin.Name)?.Manifest;
            string? schemaError = manifest == null ? null : PluginConfigSchemaValidator.Validate(json, manifest);
            if (schemaError != null)
            {
                WriteJson(context.Response, 200, new { ok = false, error = schemaError });
                return;
            }

            try
            {
                Directory.CreateDirectory(plugin.DataPath);
                string path = Path.Combine(plugin.DataPath, "config.json");
                string temp = path + ".tmp";
                File.WriteAllText(temp, json);
                if (File.Exists(path))
                    File.Replace(temp, path, null, ignoreMetadataErrors: true);
                else
                    File.Move(temp, path);

                string? reloadError = RunOnMainThread(
                    () => PluginHost.Reload(ServerConfig.Current, plugin.Name), 60000);
                WriteJson(context.Response, 200, new
                {
                    ok = true,
                    message = reloadError == null
                        ? "配置已保存并重载插件"
                        : $"配置已保存，但重载失败：{reloadError}"
                });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, error = ex.Message });
            }
        }

        private static void HandlePluginLogs(HttpListenerContext context)
        {
            string name = context.Request.QueryString["name"] ?? "";
            if (name.Length == 0)
            {
                WriteJson(context.Response, 200, new { ok = false, error = "缺少插件名" });
                return;
            }

            LogRecord[] records = Log.Recent(0, 500, LogLevel.Trace, "Plugin:" + name);
            var lines = records
                .Select(record => $"{record.Timestamp:HH:mm:ss} [{record.Level}] {record.Message}")
                .ToArray();
            WriteJson(context.Response, 200, new { ok = true, name, lines });
        }

        private static void HandlePluginUpload(HttpListenerContext context)
        {
            string rawName = context.Request.Headers["X-File-Name"]
                             ?? context.Request.QueryString["name"]
                             ?? "";
            string name = Path.GetFileName(Uri.UnescapeDataString(rawName)).Trim();
            string extension = Path.GetExtension(name).ToLowerInvariant();
            if (name.Length == 0 || (extension != ".vsp" && extension != ".zip"))
            {
                WriteJson(context.Response, 200, new { ok = false, message = "只接受 .vsp 或 .zip 插件包" });
                return;
            }

            const long maxBytes = 256L * 1024 * 1024;
            if (context.Request.ContentLength64 > maxBytes)
            {
                WriteJson(context.Response, 413, new { ok = false, message = "插件包超过 256MB" });
                return;
            }

            string temp = Path.Combine(Path.GetTempPath(), "vr-plugin-" + Guid.NewGuid().ToString("N") + extension);
            try
            {
                HttpDownloader.CopyToFile(context.Request.InputStream, temp, maxBytes, "插件包超过 256MB");

                string? validation = PluginInstaller.Validate(temp);
                if (validation != null)
                {
                    WriteJson(context.Response, 200, new { ok = false, message = validation });
                    return;
                }

                var result = RunOnMainThread(() =>
                {
                    string? installError = PluginHost.Install(ServerConfig.Current, temp, overwrite: false, out string? stem);
                    if (installError != null)
                        return new { ok = false, message = installError };

                    string? loadError = PluginHost.LoadInstalled(ServerConfig.Current, stem!);
                    return loadError == null
                        ? new { ok = true, message = $"已安装并加载插件 '{stem}'" }
                        : new { ok = true, message = $"已安装插件 '{stem}'，但加载失败：{loadError}" };
                }, 120000);

                WriteJson(context.Response, 200, result);
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, message = $"上传失败：{ex.Message}" });
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        private static void HandlePluginWebPanels(HttpListenerContext context)
        {
            List<PluginPanelInfo> panels = RunOnMainThread(() => PluginWebManager.GetPanels(), 20000);
            var payload = panels
                .Select(panel => new
                {
                    plugin = panel.Plugin,
                    id = panel.Id,
                    title = panel.Title,
                    description = panel.Description,
                    icon = panel.Icon,
                    order = panel.Order,
                    refreshSeconds = panel.RefreshSeconds,
                    html = panel.Html,
                    allowActions = panel.AllowActions
                })
                .ToArray();
            WriteJson(context.Response, 200, new { ok = true, panels = payload });
        }

        private static void HandlePluginWebAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string plugin = GetString(body, "plugin").Trim();
            string action = GetString(body, "action").Trim();
            string payload = GetString(body, "payload");

            if (plugin.Length == 0 || action.Length == 0)
            {
                WriteJson(context.Response, 200, new { ok = false, error = "缺少插件名或动作名" });
                return;
            }

            AuditLog.Write(ClientIp(context.Request), "plugin-web", $"{plugin}:{action}");

            var result = RunOnMainThread(() =>
            {
                bool ok = PluginWebManager.Invoke(plugin, action, payload, out string output, out string error);
                return new { ok, result = output, error };
            }, 60000);

            WriteJson(context.Response, 200, result);
        }

        private static void HandlePluginWebResource(HttpListenerContext context)
        {
            string plugin = context.Request.QueryString["plugin"] ?? "";
            string name = context.Request.QueryString["name"] ?? "";
            byte[]? bytes = PluginWebManager.ReadResource(plugin, name, out string contentType);
            if (bytes == null)
            {
                WriteText(context.Response, 404, "资源不存在");
                return;
            }

            context.Response.StatusCode = 200;
            context.Response.ContentType = contentType;
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Cache-Control"] = "no-cache";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }

        private static void HandlePluginPermissionGet(HttpListenerContext context)
        {
            string name = context.Request.QueryString["name"] ?? "";
            LoadedPlugin? plugin = PluginHost.FindLoaded(name);
            IPermissionService? service = plugin?.Context?.PermissionService;
            if (plugin == null || service == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "插件未加载或不支持权限节点" });
                return;
            }

            var nodes = service.All
                .Select(info => new
                {
                    node = info.Node,
                    description = info.Description,
                    defaultMode = info.Default.ToString(),
                    defaultValue = info.DefaultValue
                })
                .ToArray();

            IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> grantPairs =
                (service as PluginPermissionService)?.SnapshotGrants()
                ?? Array.Empty<KeyValuePair<string, IReadOnlyList<string>>>();
            var grants = grantPairs
                .Select(pair => new { node = pair.Key, players = pair.Value })
                .ToArray();

            WriteJson(context.Response, 200, new
            {
                ok = true,
                name = plugin.Name,
                nodes,
                grants
            });
        }

        private static void HandlePluginPermissionSet(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name").Trim();
            string action = GetString(body, "action").Trim().ToLowerInvariant();
            string player = GetString(body, "player").Trim();
            string node = GetString(body, "node").Trim();

            if (action != "grant" && action != "revoke")
            {
                WriteJson(context.Response, 200, new { ok = false, error = "未知操作" });
                return;
            }
            if (player.Length == 0 || node.Length == 0)
            {
                WriteJson(context.Response, 200, new { ok = false, error = "缺少玩家名或权限节点" });
                return;
            }

            LoadedPlugin? plugin = PluginHost.FindLoaded(name);
            IPermissionService? service = plugin?.Context?.PermissionService;
            if (plugin == null || service == null)
            {
                WriteJson(context.Response, 404, new { ok = false, error = "插件未加载或不支持权限节点" });
                return;
            }

            if (!service.All.Any(info => string.Equals(info.Node, node, StringComparison.OrdinalIgnoreCase)))
            {
                WriteJson(context.Response, 200, new { ok = false, error = $"插件没有注册权限节点 '{node}'" });
                return;
            }

            bool changed;
            if (service is PluginPermissionService internalPermissions)
            {
                changed = action == "grant"
                    ? internalPermissions.GrantFromServer(player, node)
                    : internalPermissions.RevokeFromServer(player, node);
            }
            else
            {
                changed = action == "grant"
                    ? service.Grant(player, node)
                    : service.Revoke(player, node);
            }

            AuditLog.Write(ClientIp(context.Request), "plugin-perm",
                $"{plugin.Name}:{action}:{player}:{node}");

            WriteJson(context.Response, 200, new
            {
                ok = changed,
                message = changed
                    ? (action == "grant" ? $"已授予 {player} 节点 {node}" : $"已撤销 {player} 的节点 {node}")
                    : (action == "grant" ? "授权未发生变化" : "该玩家没有这个节点")
            });
        }

        // ------------------------------------------------------------------ command / world

        private static void HandleWebCommand(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string command = GetString(body, "command").Trim();
            if (command.Length == 0)
            {
                WriteJson(context.Response, 200, new { ok = false, error = "命令不能为空" });
                return;
            }

            AuditLog.Write(ClientIp(context.Request), "command", MaskCommand(command));

            var output = new BufferingOutput();
            try
            {
                RunOnMainThread<object?>(() =>
                {
                    Program.ExecuteCommand(command, CommandSource.Console, "WebUI", 0, output);
                    return null;
                }, 30000);
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, error = "命令执行超时" });
                return;
            }

            WriteJson(context.Response, 200, new { ok = true, command, output = output.Lines });
        }

        private static void HandleServerAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();

            switch (action)
            {
                case "stop":
                    Task.Run(async () =>
                    {
                        await Task.Delay(500);
                        Program.RequestGracefulShutdown("WebUI");
                    });
                    WriteJson(context.Response, 200, new { ok = true, message = "正在保存并关闭服务器" });
                    return;

                case "restart":
                    Task.Run(async () =>
                    {
                        await Task.Delay(500);
                        Program.RequestRestart("WebUI");
                    });
                    WriteJson(context.Response, 200, new { ok = true, message = "正在保存并重启服务器" });
                    return;

                default:
                    WriteJson(context.Response, 200, new { ok = false, error = "未知操作" });
                    return;
            }
        }

        private static void HandleWorldAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string action = GetString(body, "action").ToLowerInvariant();

            try
            {
                switch (action)
                {
                    case "save":
                    {
                        var result = RunOnMainThread(() =>
                        {
                            bool ok = ServerConfig.Current.Simulation.AsyncSave
                                ? SaveManager.WriteWorldSaveAsync()
                                : SaveManager.WriteWorldSave();
                            return new
                            {
                                ok,
                                message = ok
                                    ? (ServerConfig.Current.Simulation.AsyncSave ? "已生成存档快照，正在后台写入" : "世界已保存")
                                    : "保存失败，详见日志"
                            };
                        }, 60000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "resync":
                    {
                        var result = RunOnMainThread(() =>
                        {
                            Program.ActiveServer?.ResyncAlwaysActiveLocationsToAllPeers("WebUI");
                            return new { ok = true, message = "已重新同步 AlwaysActive 地图" };
                        }, 20000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "pause":
                    case "resume":
                    case "togglepause":
                    {
                        bool pause = action == "pause" ||
                                     (action == "togglepause" && !SimulationLoop.TimePaused);
                        var result = RunOnMainThread(() =>
                        {
                            SimulationLoop.TimePaused = pause;
                            string message = pause ? "已暂停游戏时间" : "已恢复游戏时间";
                            if (Program.ActiveServer != null)
                                ServerChat.Broadcast(pause ? "服务器已暂停游戏时间。" : "服务器已恢复游戏时间。");
                            Log.Info("World", message);
                            return new { ok = true, message, timePaused = SimulationLoop.TimePaused };
                        }, 10000);
                        WriteJson(context.Response, 200, result);
                        return;
                    }

                    case "sleep":
                        Program.RunOnMainThread(() =>
                        {
                            try
                            {
                                if (Program.ActiveServer != null)
                                    OvernightCoordinator.ForceSleep(Program.ActiveServer, "WebUI");
                            }
                            catch (Exception ex)
                            {
                                Log.Warn("WebUI", $"强制进入下一天失败：{ex.Message}");
                            }
                        });
                        WriteJson(context.Response, 200, new { ok = true, message = "已请求进入下一天，请稍候" });
                        return;

                    default:
                        WriteJson(context.Response, 200, new { ok = false, error = "未知操作" });
                        return;
                }
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { ok = false, error = "操作超时" });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 500, new { ok = false, error = ex.Message });
            }
        }

        // ------------------------------------------------------------------ static assets

        private static string ResolveWebRoot() =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "webui");

        private static void ServeStatic(HttpListenerContext context, string path)
        {
            if (!string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(context.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                return;
            }

            string root = ResolveWebRoot();
            if (!Directory.Exists(root))
            {
                WriteText(context.Response, 404, "WebUI 未安装：缺少 webui 目录");
                return;
            }

            string requested = Uri.UnescapeDataString(path);
            if (requested.Length == 0 || requested == "/")
                requested = "/index.html";

            string relative = requested.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            string rootFull = Path.GetFullPath(root);
            string full = Path.GetFullPath(Path.Combine(rootFull, relative));

            if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase))
            {
                WriteJson(context.Response, 403, new { ok = false, error = "forbidden" });
                return;
            }

            if (Directory.Exists(full))
                full = Path.Combine(full, "index.html");

            if (!File.Exists(full))
            {
                WriteText(context.Response, 404, "not found");
                return;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(full);
            }
            catch (Exception ex)
            {
                WriteText(context.Response, 500, ex.Message);
                return;
            }

            context.Response.StatusCode = 200;
            context.Response.ContentType = ContentTypeFor(full);
            context.Response.ContentLength64 = bytes.Length;
            context.Response.Headers["Cache-Control"] = "no-cache";
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }

        private static string ContentTypeFor(string file)
        {
            string extension = Path.GetExtension(file).ToLowerInvariant();
            return extension switch
            {
                ".html" => "text/html; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".js" or ".mjs" => "text/javascript; charset=utf-8",
                ".json" => "application/json; charset=utf-8",
                ".svg" => "image/svg+xml",
                ".woff2" => "font/woff2",
                ".woff" => "font/woff",
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".ico" => "image/x-icon",
                ".webp" => "image/webp",
                ".txt" => "text/plain; charset=utf-8",
                _ => "application/octet-stream"
            };
        }

        private static string ClientIp(HttpListenerRequest request) =>
            request.RemoteEndPoint?.Address?.ToString() ?? "unknown";

        private static void ApplySecurityHeaders(HttpListenerResponse response)
        {
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                "img-src 'self' data: https://media.forgecdn.net https://mediafilez.forgecdn.net https://staticdelivery.nexusmods.com; " +
                "font-src 'self'; connect-src 'self'";
        }

        private static string MaskCommand(string command)
        {
            string text = command ?? "";
            if (text.StartsWith("web token", StringComparison.OrdinalIgnoreCase))
                return "web token ***";
            if (text.StartsWith("frp sakura", StringComparison.OrdinalIgnoreCase))
                return "frp sakura ***";
            return text.Length <= 300 ? text : text[..300] + "…";
        }

        private static bool IsSafeFolderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 120)
                return false;
            if (name is "." or "..")
                return false;
            if (name.Equals(SaveSelection.NewWorldChoice, StringComparison.OrdinalIgnoreCase))
                return false;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
            return !name.Contains(Path.DirectorySeparatorChar) && !name.Contains(Path.AltDirectorySeparatorChar);
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            foreach (string directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }

        // ------------------------------------------------------------------ json helpers

        private static JsonElement ReadJsonBody(HttpListenerRequest request)
        {
            string text;
            try
            {
                text = ReadBodyLimited(request, 1024 * 1024);
            }
            catch (InvalidOperationException)
            {
                return default;
            }

            if (string.IsNullOrWhiteSpace(text))
                return default;

            try
            {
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
            if (body.ValueKind == JsonValueKind.Object &&
                body.TryGetProperty(name, out JsonElement element))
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
            if (body.ValueKind == JsonValueKind.Object &&
                body.TryGetProperty(name, out JsonElement element))
            {
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int number))
                    return number;
                if (element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out int parsed))
                    return parsed;
            }
            return 0;
        }

        private static bool GetBool(JsonElement body, string name)
        {
            if (body.ValueKind == JsonValueKind.Object &&
                body.TryGetProperty(name, out JsonElement element))
            {
                return element.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => bool.TryParse(element.GetString(), out bool parsed) && parsed,
                    _ => false
                };
            }
            return false;
        }
    }
}
