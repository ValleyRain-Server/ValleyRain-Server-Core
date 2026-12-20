#pragma warning disable SYSLIB0050

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using ValleyRain.Cli;

namespace ValleyRain
{
    /// <summary>
    /// Standalone control panel (<c>--panel</c>): manages every instance under <c>instances/</c>
    /// without loading the Stardew Valley runtime. Each instance runs as its own child process
    /// (<c>--instance &lt;id&gt;</c>) with its own game port and WebUI port.
    /// </summary>
    /// <summary>Serializable status snapshot for one instance (panel API and TUI).</summary>
    internal sealed class PanelInstanceInfo
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Path { get; init; } = "";
        public DateTime CreatedAtUtc { get; init; }
        public string Status { get; init; } = "stopped";
        public bool Running { get; init; }
        public int Pid { get; init; }
        public int GamePort { get; init; }
        public int RemotePort { get; init; }
        public string RemoteBindAddress { get; init; } = "127.0.0.1";
        public bool RemoteEnabled { get; init; }
        public int? PlayersOnline { get; init; }
        public long? UptimeSeconds { get; init; }
        public string ServerVersion { get; init; } = "";
    }

    internal static class PanelHost
    {
        private sealed class PanelSettings
        {
            public bool Enabled { get; set; } = true;
            public string BindAddress { get; set; } = "127.0.0.1";
            public int Port { get; set; } = 24640;
            public string Token { get; set; } = "";
        }

        private sealed class HealthInfo
        {
            public string Version { get; init; } = "";
            public int PlayersOnline { get; init; }
            public long UptimeSeconds { get; init; }
        }

        private static readonly JsonSerializerOptions JsonReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly JsonSerializerOptions JsonWriteOptions = new()
        {
            WriteIndented = true
        };

        private static readonly JsonSerializerOptions PanelJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private static readonly ConcurrentDictionary<string, Process> Children = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, object> InstanceLocks = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object LifecycleSync = new();

        private const int MaxConcurrentRequests = 64;
        private static readonly SemaphoreSlim RequestGate = new(MaxConcurrentRequests, MaxConcurrentRequests);
        private static readonly TimeSpan RequestHardTimeout = TimeSpan.FromSeconds(120);

        internal static object InstanceLock(string id) =>
            InstanceLocks.GetOrAdd(id, _ => new object());

        private static readonly HttpClient ProbeClient = new() { Timeout = TimeSpan.FromMilliseconds(700) };
        private static readonly HttpClient ActionClient = new() { Timeout = TimeSpan.FromSeconds(4) };

        private static PanelSettings _settings = new();
        private static HttpListener? _listener;
        private static volatile bool _running;
        private static string _prefix = "";

        public static bool IsRequested(string[] args) =>
            args.Any(argument => string.Equals(argument, "--panel", StringComparison.OrdinalIgnoreCase));

        public static int Run(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            Terminal.Initialize(args);
            InstanceStore.EnsureStore();
            _settings = LoadSettings(args);
            if (!_settings.Enabled)
            {
                Console.WriteLine("[Panel] 面板已在 panel.json 中禁用（Enabled=false）。");
                return 1;
            }

            string bind = NormalizeBindHost(_settings.BindAddress);
            string prefix = $"http://{bind}:{_settings.Port}/";
            try
            {
                var listener = new HttpListener();
                listener.Prefixes.Add(prefix);
                try
                {
                    // Bound slowloris-style connections: headers, request body and idle sockets.
                    if (OperatingSystem.IsWindows())
                    {
                        HttpListenerTimeoutManager timeouts = listener.TimeoutManager;
                        timeouts.HeaderWait = TimeSpan.FromSeconds(15);
                        timeouts.IdleConnection = TimeSpan.FromSeconds(30);
                        timeouts.EntityBody = TimeSpan.FromSeconds(30);
                        timeouts.DrainEntityBody = TimeSpan.FromSeconds(15);
                        timeouts.RequestQueue = TimeSpan.FromSeconds(60);
                        timeouts.MinSendBytesPerSecond = 512;
                    }
                }
                catch
                {
                    // HttpListenerTimeoutManager is Windows-specific; hard request timeout still applies.
                }
                listener.Start();
                _listener = listener;
                _prefix = prefix;
                BrowserPanelUrl = $"http://{WebUiLauncher.NormalizeHost(_settings.BindAddress)}:{_settings.Port}/";
                _running = true;
            }

            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Panel] 无法在 http://{_settings.BindAddress}:{_settings.Port}/ 启动面板：{ex.Message}");
                Console.Error.WriteLine("[Panel] 请检查端口占用，或修改 panel.json 的 BindAddress / Port。");
                return 1;
            }

            Console.WriteLine($"[Panel] 谷雨端面板 v{Banner.Version} 已启动：http://{_settings.BindAddress}:{_settings.Port}/");
            Console.WriteLine($"[Panel] 实例目录：{InstanceStore.InstancesRoot}（{InstanceStore.ListIds().Count} 个实例）");
            if (string.IsNullOrWhiteSpace(_settings.Token))
                Console.WriteLine("[Panel] 未设置面板 Token：仅允许本机回环地址访问。");
            foreach (string message in InstanceStore.DrainStartupMessages())
                Console.WriteLine("[Panel] " + message);

            PanelInstanceCache.Start();

            var acceptThread = new Thread(() => AcceptLoop(_listener))
            {
                IsBackground = true,
                Name = "PanelHttp"
            };
            acceptThread.Start();

            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Set();
            };

            bool wantsTui = args.Any(argument => string.Equals(argument, "--tui", StringComparison.OrdinalIgnoreCase));
            bool canTui = Terminal.IsInteractive && !Console.IsInputRedirected && Terminal.UseColor;
            if (wantsTui && canTui)
            {
                PanelTui.Run(args, stop);
            }
            else
            {
                if (wantsTui)
                    Console.WriteLine("[Panel] 当前终端不支持全屏 TUI，继续以无界面面板模式运行。");
                stop.Wait();
            }

            _running = false;
            PanelInstanceCache.Stop();
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            Console.WriteLine("[Panel] 面板已停止。");
            return 0;
        }

        private static PanelSettings LoadSettings(string[] args)
        {
            string path = Path.Combine(InstanceContext.SharedRoot, "panel.json");
            var settings = new PanelSettings();
            bool exists = File.Exists(path);
            if (exists)
            {
                try
                {
                    PanelSettings? loaded = JsonSerializer.Deserialize<PanelSettings>(
                        File.ReadAllText(path), JsonReadOptions);
                    if (loaded != null)
                        settings = loaded;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Panel] 读取 panel.json 失败（使用默认值）：{ex.Message}");
                }
            }

            settings.BindAddress = string.IsNullOrWhiteSpace(settings.BindAddress)
                ? "127.0.0.1"
                : settings.BindAddress.Trim();
            if (settings.Port is < 1024 or > 65535)
                settings.Port = 24640;
            settings.Token = settings.Token?.Trim() ?? "";

            // Persist defaults before applying command-line/environment overrides so secrets
            // supplied via VALLEY_PANEL_TOKEN are never written into panel.json on first run.
            if (!exists)
            {
                try
                {
                    File.WriteAllText(path, JsonSerializer.Serialize(settings, JsonWriteOptions));
                }
                catch
                {
                }
            }

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--panel-port", StringComparison.OrdinalIgnoreCase) &&
                    i + 1 < args.Length && int.TryParse(args[i + 1], out int port) &&
                    port is >= 1024 and <= 65535)
                {
                    settings.Port = port;
                }
                else if (string.Equals(args[i], "--panel-bind", StringComparison.OrdinalIgnoreCase) &&
                         i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    settings.BindAddress = args[i + 1].Trim();
                }
            }

            string? envToken = Environment.GetEnvironmentVariable("VALLEY_PANEL_TOKEN");
            if (envToken != null)
                settings.Token = envToken.Trim();

            return settings;
        }

        // ------------------------------------------------------------------ HTTP loop

        private static void AcceptLoop(HttpListener listener)
        {
            while (_running)
            {
                HttpListenerContext context;
                try
                {
                    context = listener.GetContext();
                }
                catch
                {
                    break;
                }

                if (!RequestGate.Wait(50))
                {
                    try
                    {
                        WriteJson(context.Response, 503, new { ok = false, error = "panel busy, retry later" });
                    }
                    catch
                    {
                        try { context.Response.Abort(); } catch { }
                    }
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ =>
                {
                    Timer? timeoutTimer = null;
                    try
                    {
                        timeoutTimer = new Timer(_ =>
                        {
                            try { context.Response.Abort(); } catch { }
                        }, null, RequestHardTimeout, Timeout.InfiniteTimeSpan);
                        HandleSafely(context);
                    }
                    finally
                    {
                        try { timeoutTimer?.Dispose(); } catch { }
                        RequestGate.Release();
                    }
                });
            }
        }

        private static void HandleSafely(HttpListenerContext context)
        {
            try
            {
                Handle(context);
            }
            catch (Exception ex)
            {
                try { WriteJson(context.Response, 500, new { ok = false, error = ex.Message }); }
                catch
                {
                    try { context.Response.Abort(); } catch { }
                }
            }
        }

        private static void Handle(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            ApplySecurityHeaders(context.Response);

            string path = (request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (path.Length == 0)
                path = "/";

            if (path.StartsWith("/i/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/i", StringComparison.OrdinalIgnoreCase))
            {
                PanelWebUi.Handle(context, path);
                return;
            }

            if (path.StartsWith("/api/panel", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(path, "/api/panel/ping", StringComparison.OrdinalIgnoreCase))
                {
                    WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        service = "panel",
                        version = Banner.Version,
                        authRequired = !string.IsNullOrWhiteSpace(_settings.Token),
                        instancesRoot = InstanceStore.InstancesRoot
                    });
                    return;
                }

                if (!AuthorizeRequest(request))
                {
                    bool required = !string.IsNullOrWhiteSpace(_settings.Token);
                    WriteJson(context.Response, 401, new { ok = false, error = "unauthorized", authRequired = required });
                    return;
                }

                HandlePanelApi(context, path.ToLowerInvariant());
                return;
            }

            ServeStatic(context, path);
        }

        private static void HandlePanelApi(HttpListenerContext context, string path)
        {
            bool isPost = string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

            switch (path)
            {
                case "/api/panel/instances":
                    if (isPost)
                    {
                        WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                        return;
                    }
                    WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        instances = PanelInstanceCache.Snapshot(),
                        panel = new
                        {
                            version = Banner.Version,
                            port = _settings.Port,
                            bindAddress = _settings.BindAddress
                        }
                    });
                    return;

                case "/api/panel/instances/create":
                    if (!isPost)
                    {
                        WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                        return;
                    }
                    HandleInstanceCreate(context);
                    return;

                case "/api/panel/instances/action":
                    if (!isPost)
                    {
                        WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                        return;
                    }
                    HandleInstanceAction(context);
                    return;

                case "/api/panel/instances/logs":
                    HandleInstanceLogs(context);
                    return;

                case "/api/panel/instances/edit":
                    if (!isPost)
                    {
                        WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                        return;
                    }
                    HandleInstanceEdit(context);
                    return;

                default:
                    WriteJson(context.Response, 404, new { ok = false, error = "not found" });
                    return;
            }
        }

        // ------------------------------------------------------------------ instance API

        internal static List<PanelInstanceInfo> GetInstances()
        {
            var items = new List<PanelInstanceInfo>();
            foreach (string id in InstanceStore.ListIds())
                items.Add(BuildInstanceInfo(id));
            return items;
        }

        internal static PanelInstanceInfo BuildInstanceInfo(string id)
        {
            InstanceMetadata meta = InstanceStore.LoadMeta(id);
            InstanceRuntimeConfig config = InstanceStore.LoadRuntimeConfig(id);
            bool alive = TryGetAlivePid(id, out int pid);
            HealthInfo? health = null;
            if (alive && config.RemoteEnabled)
                TryProbeHealth(config, out health);

            string status = !alive
                ? "stopped"
                : health != null || !config.RemoteEnabled
                    ? "running"
                    : "starting";

            return new PanelInstanceInfo
            {
                Id = id,
                Name = meta.Name,
                Path = InstanceStore.GetInstanceRoot(id),
                CreatedAtUtc = meta.CreatedAtUtc,
                Status = status,
                Running = alive,
                Pid = pid,
                GamePort = config.GamePort,
                RemotePort = config.RemotePort,
                RemoteBindAddress = config.RemoteBindAddress,
                RemoteEnabled = config.RemoteEnabled,
                PlayersOnline = health?.PlayersOnline,
                UptimeSeconds = health?.UptimeSeconds,
                ServerVersion = health?.Version ?? ""
            };
        }

        internal static bool TryCreateInstance(
            string name, string id, string? cloneFrom, out InstanceMetadata? metadata, out string error)
        {
            lock (LifecycleSync)
            {
                metadata = null;
                error = "";
                name = (name ?? "").Trim();
                id = (id ?? "").Trim();
                cloneFrom = string.IsNullOrWhiteSpace(cloneFrom) ? null : cloneFrom!.Trim();

                if (name.Length == 0)
                {
                    error = "请输入实例名称。";
                    return false;
                }

                if (cloneFrom != null && TryGetAlivePid(cloneFrom, out _))
                {
                    error = "请先停止要复制的源实例，再创建副本。";
                    return false;
                }

                if (id.Length == 0)
                    id = GenerateInstanceId(name);

                if (!InstanceStore.CreateInstance(id, name, cloneFrom, new[] { _settings.Port }, out metadata, out error))
                    return false;

                return true;
            }
        }

        internal static bool TryDeleteInstance(string id, out string message, out string error)
        {
            lock (InstanceLock(id))
            {
                message = "";
                error = "";
                if (!InstanceStore.IsValidId(id) || !Directory.Exists(InstanceStore.GetInstanceRoot(id)))
                {
                    error = $"实例 '{id}' 不存在。";
                    return false;
                }
                if (TryGetAlivePid(id, out _))
                {
                    error = "实例正在运行，请先停止再删除。";
                    return false;
                }
                if (!InstanceStore.DeleteInstance(id, out string deleteError))
                {
                    error = deleteError;
                    return false;
                }
                Children.TryRemove(id, out _);
                InstanceLocks.TryRemove(id, out _);
                message = "实例已移入 instances/.trash。";
                return true;
            }
        }

        private static void HandleInstanceCreate(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string name = GetString(body, "name").Trim();
            string id = GetString(body, "id").Trim();
            string cloneFrom = GetString(body, "cloneFrom").Trim();

            if (!TryCreateInstance(name, id, cloneFrom.Length > 0 ? cloneFrom : null,
                    out InstanceMetadata? metadata, out string error))
            {
                WriteJson(context.Response, 200, new { ok = false, error });
                return;
            }

            PanelInstanceCache.RefreshNow();
            WriteJson(context.Response, 200, new
            {
                ok = true,
                message = $"已创建实例「{metadata!.Name}」（{metadata.Id}）。",
                instance = BuildInstanceInfo(metadata.Id)
            });
        }

        private static void HandleInstanceAction(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string id = GetString(body, "id").Trim();
            string action = GetString(body, "action").Trim().ToLowerInvariant();

            if (!InstanceStore.IsValidId(id) || !Directory.Exists(InstanceStore.GetInstanceRoot(id)))
            {
                WriteJson(context.Response, 200, new { ok = false, error = $"实例 '{id}' 不存在。" });
                return;
            }

            switch (action)
            {
                case "start":
                {
                    if (!TryStartInstance(id, out string error))
                    {
                        WriteJson(context.Response, 200, new { ok = false, error });
                        return;
                    }
                    PanelInstanceCache.RefreshNow();
                    WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        message = "已启动实例，正在加载世界…",
                        instance = BuildInstanceInfo(id)
                    });
                    return;
                }

                case "stop":
                {
                    if (!TryStopInstance(id, out string message, out string error))
                    {
                        WriteJson(context.Response, 200, new { ok = false, error });
                        return;
                    }
                    PanelInstanceCache.RefreshNow();
                    WriteJson(context.Response, 200, new { ok = true, message, instance = BuildInstanceInfo(id) });
                    return;
                }

                case "restart":
                {
                    bool alive = TryGetAlivePid(id, out _);
                    if (alive && !TryStopInstance(id, out _, out string stopError))
                    {
                        WriteJson(context.Response, 200, new { ok = false, error = stopError });
                        return;
                    }
                    if (!TryStartInstance(id, out string startError))
                    {
                        WriteJson(context.Response, 200, new { ok = false, error = startError });
                        return;
                    }
                    PanelInstanceCache.RefreshNow();
                    WriteJson(context.Response, 200, new
                    {
                        ok = true,
                        message = "已请求重启实例。",
                        instance = BuildInstanceInfo(id)
                    });
                    return;
                }

                case "delete":
                {
                    if (!TryDeleteInstance(id, out string message, out string deleteError))
                    {
                        WriteJson(context.Response, 200, new { ok = false, error = deleteError });
                        return;
                    }
                    PanelInstanceCache.RefreshNow();
                    WriteJson(context.Response, 200, new { ok = true, message });
                    return;
                }

                default:
                    WriteJson(context.Response, 200, new { ok = false, error = $"未知操作：{action}" });
                    return;
            }
        }

        private static void HandleInstanceEdit(HttpListenerContext context)
        {
            JsonElement body = ReadJsonBody(context.Request);
            string id = GetString(body, "id").Trim();
            string path = GetString(body, "path");

            if (!InstanceStore.IsValidId(id) || !Directory.Exists(InstanceStore.GetInstanceRoot(id)))
            {
                WriteJson(context.Response, 200, new { ok = false, error = $"实例 '{id}' 不存在。" });
                return;
            }

            bool ok = TextEditorLauncher.OpenGui(InstanceStore.GetInstanceRoot(id), path, out string message);
            WriteJson(context.Response, 200, new { ok, message, editor = "textm" });
        }

        private static void HandleInstanceLogs(HttpListenerContext context)
        {
            string id = (context.Request.QueryString["id"] ?? "").Trim();
            int lines = 200;
            if (int.TryParse(context.Request.QueryString["lines"], out int requested))
                lines = Math.Clamp(requested, 1, 2000);

            if (!InstanceStore.IsValidId(id) || !Directory.Exists(InstanceStore.GetInstanceRoot(id)))
            {
                WriteJson(context.Response, 200, new { ok = false, error = $"实例 '{id}' 不存在。" });
                return;
            }

            string logDirectory = InstanceStore.GetLogDirectory(id);
            if (!Directory.Exists(logDirectory))
            {
                WriteJson(context.Response, 200, new { ok = true, file = "", lines = Array.Empty<string>(), message = "暂无日志。" });
                return;
            }

            FileInfo? newest = new DirectoryInfo(logDirectory)
                .GetFiles("*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();

            if (newest == null)
            {
                WriteJson(context.Response, 200, new { ok = true, file = "", lines = Array.Empty<string>(), message = "暂无日志。" });
                return;
            }

            try
            {
                IReadOnlyList<string> tail = ReadTailLines(newest.FullName, lines);
                WriteJson(context.Response, 200, new
                {
                    ok = true,
                    file = newest.Name,
                    lines = tail
                });
            }
            catch (Exception ex)
            {
                WriteJson(context.Response, 200, new { ok = false, error = $"读取日志失败：{ex.Message}" });
            }
        }

        // ------------------------------------------------------------------ process control

        internal static bool TryStartInstance(string id, out string error)
        {
            lock (InstanceLock(id))
            {
                error = "";
                if (TryGetAlivePid(id, out _))
                {
                    error = "实例已在运行。";
                    return false;
                }

                string exe = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(exe))
                {
                    error = "无法确定可执行文件路径。";
                    return false;
                }

                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = exe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = InstanceContext.SharedRoot
                    };

                    string processName = Path.GetFileNameWithoutExtension(exe);
                    if (string.Equals(processName, "dotnet", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] original = Environment.GetCommandLineArgs();
                        if (original.Length > 0)
                            startInfo.ArgumentList.Add(original[0]);
                    }

                    startInfo.ArgumentList.Add("--instance");
                    startInfo.ArgumentList.Add(id);
                    startInfo.ArgumentList.Add("--non-interactive");
                    startInfo.ArgumentList.Add("--no-tui");
                    startInfo.Environment["VALLEY_NON_INTERACTIVE"] = "1";

                    Process? process = Process.Start(startInfo);
                    if (process == null)
                    {
                        error = "实例进程启动失败。";
                        return false;
                    }

                    Children[id] = process;
                    process.EnableRaisingEvents = true;
                    process.Exited += (_, _) =>
                    {
                        if (Children.TryGetValue(id, out Process? current) && ReferenceEquals(current, process))
                            Children.TryRemove(id, out _);
                    };
                    return true;
                }
                catch (Exception ex)
                {
                    error = $"启动实例失败：{ex.Message}";
                    return false;
                }
            }
        }

        internal static bool TryStopInstance(string id, out string message, out string error)
        {
            // Per-instance lock: a slow graceful stop only serializes operations on this instance,
            // never create/start/stop of unrelated instances on the panel.
            lock (InstanceLock(id))
            {
                message = "";
                error = "";

                bool alive = TryGetAlivePid(id, out _);
                if (!alive)
                {
                    Children.TryRemove(id, out _);
                    ClearRunPid(id);
                    message = "实例未在运行。";
                    return true;
                }

                InstanceRuntimeConfig config = InstanceStore.LoadRuntimeConfig(id);

                // Prefer the instance's own graceful shutdown endpoint so the world is saved.
                bool gracefulRequested = false;
                if (config.RemoteEnabled)
                {
                    try
                    {
                        if (SendServerAction(config, "stop"))
                            gracefulRequested = true;
                    }
                    catch
                    {
                    }
                }

                if (gracefulRequested)
                {
                    for (int waited = 0; waited < 125; waited++)
                    {
                        if (!TryGetAlivePid(id, out _))
                        {
                            Children.TryRemove(id, out _);
                            ClearRunPid(id);
                            message = "实例已保存并停止。";
                            return true;
                        }
                        Thread.Sleep(200);
                    }
                }

                try
                {
                    if (TryGetAlivePid(id, out int pid))
                    {
                        using Process process = Process.GetProcessById(pid);
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(5000);
                    }

                    if (Children.TryGetValue(id, out Process? child))
                    {
                        try
                        {
                            if (!child.HasExited)
                            {
                                child.Kill(entireProcessTree: true);
                                child.WaitForExit(3000);
                            }
                        }
                        catch
                        {
                        }
                    }

                    for (int waited = 0; waited < 25 && TryGetAlivePid(id, out _); waited++)
                        Thread.Sleep(200);

                    Children.TryRemove(id, out _);
                    ClearRunPid(id);
                }
                catch (Exception ex)
                {
                    error = $"停止实例失败：{ex.Message}";
                    return false;
                }

                message = gracefulRequested ? "实例未在超时内退出，已强制结束进程。" : "实例未启用 WebUI，已结束进程。";
                return true;
            }
        }

        internal static bool TryGetAlivePid(string id, out int pid)
        {
            pid = 0;
            if (Children.TryGetValue(id, out Process? child))
            {
                try
                {
                    if (!child.HasExited)
                    {
                        pid = child.Id;
                        return true;
                    }
                }
                catch
                {
                }

                Children.TryRemove(id, out _);
            }

            int filePid = InstanceStore.ReadRunPid(id);
            if (filePid > 0)
            {
                try
                {
                    using Process process = Process.GetProcessById(filePid);
                    if (!process.HasExited && LooksLikeServerProcess(process))
                    {
                        pid = filePid;
                        return true;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        private static bool LooksLikeServerProcess(Process process)
        {
            try
            {
                string name = process.ProcessName ?? "";
                return name.IndexOf("ValleyRain", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       name.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void ClearRunPid(string id)
        {
            try
            {
                string path = Path.Combine(InstanceStore.GetInstanceRoot(id), "run.pid");
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private static bool SendServerAction(InstanceRuntimeConfig config, string action)
        {
            string host = NormalizeProbeHost(config.RemoteBindAddress);
            string url = $"http://{host}:{config.RemotePort}/api/server/action";

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            if (!string.IsNullOrWhiteSpace(config.RemoteToken))
                request.Headers.TryAddWithoutValidation("X-Auth-Token", config.RemoteToken);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { action }), Encoding.UTF8, "application/json");

            using HttpResponseMessage response = ActionClient.Send(request);
            if (!response.IsSuccessStatusCode)
                return false;

            string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                return document.RootElement.TryGetProperty("ok", out JsonElement ok) &&
                       ok.ValueKind == JsonValueKind.True;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryProbeHealth(InstanceRuntimeConfig config, out HealthInfo? info)
        {
            info = null;
            string host = NormalizeProbeHost(config.RemoteBindAddress);
            string url = $"http://{host}:{config.RemotePort}/health";

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(config.RemoteToken))
                    request.Headers.TryAddWithoutValidation("X-Auth-Token", config.RemoteToken);

                using HttpResponseMessage response = ProbeClient.Send(request);
                if (!response.IsSuccessStatusCode)
                    return false;

                string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                using JsonDocument document = JsonDocument.Parse(text);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return false;

                string status = root.TryGetProperty("status", out JsonElement s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString() ?? ""
                    : "";
                if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                    return false;

                info = new HealthInfo
                {
                    Version = root.TryGetProperty("version", out JsonElement v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString() ?? ""
                        : "",
                    PlayersOnline = root.TryGetProperty("playersOnline", out JsonElement p) && p.TryGetInt32(out int players)
                        ? players
                        : 0,
                    UptimeSeconds = root.TryGetProperty("uptimeSeconds", out JsonElement u) && u.TryGetInt64(out long uptime)
                        ? uptime
                        : 0
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeProbeHost(string bindAddress)
        {
            string bind = (bindAddress ?? "").Trim();
            if (bind.Length == 0 ||
                bind is "0.0.0.0" or "::" or "[::]" or "*" or "+" or "localhost")
            {
                return "127.0.0.1";
            }
            return bind;
        }

        private static string NormalizeBindHost(string bindAddress)
        {
            string bind = (bindAddress ?? "").Trim();
            if (bind.Length == 0 || bind == "127.0.0.1" || bind.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                return "127.0.0.1";
            if (bind is "0.0.0.0" or "::" or "*" or "+")
                return "+";
            return bind;
        }

        // ------------------------------------------------------------------ helpers

        private static string GenerateInstanceId(string name)
        {
            var builder = new StringBuilder();
            foreach (char ch in name.Trim().ToLowerInvariant())
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                    builder.Append(ch);
                else if (ch is ' ' or '-' or '_' && builder.Length > 0 && builder[^1] != '-')
                    builder.Append('-');
            }

            string id = builder.ToString().Trim('-');
            if (id.Length == 0)
                id = "inst";
            if (id.Length > 24)
                id = id[..24].TrimEnd('-');
            if (id.Length == 0)
                id = "inst";

            string candidate = id;
            int suffix = 2;
            while (Directory.Exists(InstanceStore.GetInstanceRoot(candidate)))
            {
                candidate = $"{id}-{suffix}";
                suffix++;
            }
            return candidate;
        }

        internal static IReadOnlyList<string> ReadInstanceLogTail(string id, int maxLines)
        {
            string logDirectory = InstanceStore.GetLogDirectory(id);
            if (!Directory.Exists(logDirectory))
                return Array.Empty<string>();

            FileInfo? newest = new DirectoryInfo(logDirectory)
                .GetFiles("*.log")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
            if (newest == null)
                return Array.Empty<string>();

            try
            {
                return ReadTailLines(newest.FullName, Math.Clamp(maxLines, 1, 2000));
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        internal static void LogLine(string message)
        {
            Terminal.WriteLine($"[Panel] {message}");
        }

        internal static string PanelPrefix => _prefix;

        /// <summary>Browser-usable panel root URL (multi-instance page); wildcard binds map to 127.0.0.1.</summary>
        internal static string BrowserPanelUrl { get; private set; } = "http://127.0.0.1:24640/";

        internal static int PanelPort => _settings.Port;

        internal static IReadOnlyList<string> ReadTailLines(string path, int maxLines)
        {
            const int maxBytes = 512 * 1024;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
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

            string text = Encoding.UTF8.GetString(buffer, 0, offset);
            if (toRead < length)
            {
                int newline = text.IndexOf('\n');
                if (newline >= 0 && newline + 1 < text.Length)
                    text = text[(newline + 1)..];
            }

            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            if (lines.Length > 0 && lines[^1].Length == 0)
                lines = lines[..^1];
            if (lines.Length > maxLines)
                lines = lines[^maxLines..];
            return lines;
        }

        internal static bool AuthorizeRequest(HttpListenerRequest request)
        {
            string token = _settings.Token ?? "";
            if (!string.IsNullOrWhiteSpace(token))
            {
                string? provided = request.Headers["X-Auth-Token"] ?? request.QueryString["token"];
                return string.Equals(provided, token, StringComparison.Ordinal);
            }

            return request.RemoteEndPoint != null && IPAddress.IsLoopback(request.RemoteEndPoint.Address);
        }

        internal static string ResolveWebRoot() => Path.Combine(InstanceContext.SharedRoot, "webui");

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
            if (requested.Length == 0 || requested == "/" || requested == "/panel")
                requested = "/panel.html";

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
                full = Path.Combine(full, "panel.html");
            if (!File.Exists(full))
            {
                WriteText(context.Response, 404, "not found");
                return;
            }

            byte[] bytes = File.ReadAllBytes(full);
            context.Response.StatusCode = 200;
            context.Response.ContentType = ContentTypeFor(full);
            context.Response.ContentLength64 = bytes.Length;
            context.Response.Headers["Cache-Control"] = "no-cache";
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }

        internal static string ContentTypeFor(string file)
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
                ".ico" => "image/x-icon",
                _ => "application/octet-stream"
            };
        }

        internal static void ApplySecurityHeaders(HttpListenerResponse response)
        {
            response.Headers["X-Content-Type-Options"] = "nosniff";
            response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                "img-src 'self' data: https://media.forgecdn.net https://mediafilez.forgecdn.net https://staticdelivery.nexusmods.com; " +
                "font-src 'self'; connect-src 'self'";
        }

        internal static void WriteJson(HttpListenerResponse response, int status, object body)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body, PanelJsonOptions);
            response.StatusCode = status;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            try
            {
                response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            finally
            {
                try { response.Close(); } catch { }
            }
        }

        internal static void WriteText(HttpListenerResponse response, int status, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body ?? "");
            response.StatusCode = status;
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            try
            {
                response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            finally
            {
                try { response.Close(); } catch { }
            }
        }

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
                string text = ReadBodyLimited(request, 64 * 1024);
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
    }
}
