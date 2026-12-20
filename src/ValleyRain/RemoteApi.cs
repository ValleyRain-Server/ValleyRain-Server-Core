#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using StardewValley;

namespace ValleyRain
{
    /// <summary>
    /// Optional local HTTP endpoint exposing <c>/health</c>, <c>/metrics</c>, <c>/status</c> and
    /// <c>/command</c>. Binds to a loopback address by default; <c>/command</c> requires the
    /// configured <c>X-Auth-Token</c> and runs on the authoritative simulation thread.
    /// </summary>
    internal static partial class RemoteApi
    {
        private static readonly object Sync = new();
        private static HttpListener? _listener;
        private static Thread? _thread;
        private static volatile bool _running;
        private static string _prefix = "";
        private static string _browserUrl = "";

        public static bool IsRunning => _running;
        public static string Prefix => _prefix;

        /// <summary>Browser-usable instance WebUI root URL; wildcard binds map to 127.0.0.1.</summary>
        public static string BrowserUrl => _browserUrl;

        public static void Start()
        {
            ServerConfig.RemoteSection config = ServerConfig.Current.Remote;
            if (!config.Enabled)
                return;

            lock (Sync)
            {
                if (_running)
                    return;

                string prefix = $"http://{config.BindAddress}:{config.Port}/";
                try
                {
                    var listener = new HttpListener();
                    listener.Prefixes.Add(prefix);
                    listener.Start();
                    _listener = listener;
                    _prefix = prefix;
                    _browserUrl = $"http://{WebUiLauncher.NormalizeHost(config.BindAddress)}:{config.Port}/";
                    _running = true;
                    _thread = new Thread(() => AcceptLoop(listener))
                    {
                        IsBackground = true,
                        Name = "RemoteApi"
                    };
                    _thread.Start();
                    Log.Info("Remote", $"HTTP 接口已启动：{prefix}（/health /metrics /status /command）");
                    if (string.IsNullOrWhiteSpace(config.Token))
                        Log.Warn("Remote", "Remote.Token 为空：/status 对外开放，/command 已禁用。建议设置 Token。");
                }
                catch (Exception ex)
                {
                    Log.Warn("Remote", $"无法在 {prefix} 启动 HTTP 接口：{ex.Message}");
                }
            }
        }

        public static void Stop()
        {
            lock (Sync)
            {
                if (!_running)
                    return;
                _running = false;
                try { _listener?.Stop(); } catch { }
                try { _listener?.Close(); } catch { }
                _listener = null;
                Log.Info("Remote", "HTTP 接口已停止。");
            }
        }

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

                ThreadPool.QueueUserWorkItem(_ => HandleSafely(context));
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
                Log.Warn("Remote", $"处理 {context.Request.RawUrl} 失败：{ex.Message}");
                try { WriteJson(context.Response, 500, new { error = ex.Message }); } catch { }
            }
        }

        private static void Handle(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            string path = (request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (path.Length == 0)
                path = "/";

            switch (path.ToLowerInvariant())
            {
                case "/health":
                    if (!Authorize(request, allowAnonymousWithoutToken: true))
                    {
                        WriteJson(context.Response, 401, new { error = "unauthorized" });
                        return;
                    }
                    WriteJson(context.Response, 200, new
                    {
                        status = "ok",
                        version = Banner.Version,
                        uptimeSeconds = UptimeSeconds(),
                        playersOnline = Program.ActiveServer?.ActivePeerCount ?? 0
                    });
                    return;

                case "/metrics":
                    if (!Authorize(request, allowAnonymousWithoutToken: true))
                    {
                        WriteJson(context.Response, 401, new { error = "unauthorized" });
                        return;
                    }
                    WriteText(context.Response, 200, BuildMetrics());
                    return;

                case "/status":
                    if (!Authorize(request, allowAnonymousWithoutToken: true))
                    {
                        WriteJson(context.Response, 401, new { error = "unauthorized" });
                        return;
                    }
                    object? status;
                    try
                    {
                        status = RunOnMainThread(BuildStatus, 5000);
                    }
                    catch (TimeoutException)
                    {
                        WriteJson(context.Response, 504, new { error = "timeout" });
                        return;
                    }
                    WriteJson(context.Response, 200, status);
                    return;

                case "/command":
                    HandleCommand(context);
                    return;

                default:
                    // WebUI API and static assets.
                    HandleWeb(context, path);
                    return;
            }
        }

        private static void HandleCommand(HttpListenerContext context)
        {
            if (!Authorize(context.Request, allowAnonymousWithoutToken: false))
            {
                WriteJson(context.Response, 401, new { error = "unauthorized" });
                return;
            }

            string line;
            try
            {
                line = ReadBodyLimited(context.Request, 64 * 1024);
            }
            catch (InvalidOperationException)
            {
                WriteJson(context.Response, 413, new { error = "request body too large" });
                return;
            }

            line = (line ?? "").Trim();
            if (line.Length == 0)
            {
                WriteJson(context.Response, 400, new { error = "empty command" });
                return;
            }

            var output = new BufferingOutput();
            try
            {
                RunOnMainThread<object?>(() =>
                {
                    Program.ExecuteCommand(line, CommandSource.Console, "Remote", 0, output);
                    return null;
                }, 10000);
            }
            catch (TimeoutException)
            {
                WriteJson(context.Response, 504, new { error = "timeout" });
                return;
            }

            WriteJson(context.Response, 200, new
            {
                ok = true,
                command = line,
                output = output.Lines
            });
        }

        private static bool Authorize(HttpListenerRequest request, bool allowAnonymousWithoutToken)
        {
            string token = ServerConfig.Current.Remote.Token ?? "";
            if (string.IsNullOrWhiteSpace(token))
                return allowAnonymousWithoutToken;

            string? provided = request.Headers["X-Auth-Token"];
            if (string.IsNullOrEmpty(provided))
                provided = request.QueryString["token"];
            return string.Equals(provided, token, StringComparison.Ordinal);
        }

        private static object BuildStatus()
        {
            HeadlessGameServer? server = Program.ActiveServer;
            var players = new List<object>();
            if (server != null)
            {
                foreach (KeyValuePair<long, Lidgren.Network.NetConnection> pair in server.ActivePeers)
                {
                    Game1.otherFarmers.TryGetValue(pair.Key, out Farmer? farmer);
                    players.Add(new
                    {
                        id = pair.Key,
                        name = farmer?.Name ?? "?",
                        location = farmer?.currentLocation?.NameOrUniqueName ?? "?",
                        tileX = (int)((farmer?.Position.X ?? 0f) / 64f),
                        tileY = (int)((farmer?.Position.Y ?? 0f) / 64f),
                        pingMs = Math.Round(server.getPingToClient(pair.Key))
                    });
                }
            }

            return new
            {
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
                players
            };
        }

        private static string BuildMetrics()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# ValleyRain {Banner.Version}");
            sb.AppendLine($"uptime_seconds {UptimeSeconds()}");
            sb.AppendLine($"players_online {Program.ActiveServer?.ActivePeerCount ?? 0}");
            sb.AppendLine($"players_max {ServerConfig.Current.World.MaxFarmhands}");
            sb.AppendLine($"connections {Program.ActiveServer?.connectionsCount ?? 0}");
            sb.AppendLine($"net_packets_sent {Program.ActiveServer?.PacketsSent ?? 0}");
            sb.AppendLine($"net_packets_received {Program.ActiveServer?.PacketsReceived ?? 0}");
            sb.AppendLine($"net_bytes_sent {Program.ActiveServer?.BytesSent ?? 0}");
            sb.AppendLine($"net_bytes_received {Program.ActiveServer?.BytesReceived ?? 0}");
            sb.AppendLine($"net_sent_kbps {(Program.ActiveServer?.LastSentKBps ?? 0):F1}");
            sb.AppendLine($"net_recv_kbps {(Program.ActiveServer?.LastReceivedKBps ?? 0):F1}");
            sb.AppendLine($"tick_count {SimulationLoop.TickCount}");
            sb.AppendLine($"tick_last_ms {SimulationLoop.LastTickMs:F2}");
            sb.AppendLine($"tick_average_ms {SimulationLoop.AverageTickMs:F2}");
            sb.AppendLine($"slow_tick_count {SimulationLoop.SlowTickCount}");

            try
            {
                using Process process = Process.GetCurrentProcess();
                sb.AppendLine($"working_set_mb {process.WorkingSet64 / 1024.0 / 1024.0:F1}");
                sb.AppendLine($"gc_heap_mb {GC.GetTotalMemory(false) / 1024.0 / 1024.0:F1}");
                sb.AppendLine($"thread_count {process.Threads.Count}");
            }
            catch
            {
            }

            return sb.ToString();
        }

        private static long UptimeSeconds()
        {
            try
            {
                using Process process = Process.GetCurrentProcess();
                return (long)(DateTime.Now - process.StartTime).TotalSeconds;
            }
            catch
            {
                return 0;
            }
        }

        internal static T RunOnMainThread<T>(Func<T> work, int timeoutMs)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            int abandoned = 0;

            Program.RunOnMainThread(() =>
            {
                // If the waiting HTTP request already timed out, skip the side effects instead
                // of executing the command late and throwing on a disposed wait handle.
                if (Volatile.Read(ref abandoned) != 0)
                    return;
                try
                {
                    completion.TrySetResult(work());
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            });

            if (!completion.Task.Wait(timeoutMs))
            {
                Interlocked.Exchange(ref abandoned, 1);
                throw new TimeoutException("The simulation thread did not respond in time.");
            }

            return completion.Task.GetAwaiter().GetResult();
        }

        /// <summary>Reads a request body with a hard size cap so a public endpoint cannot be memory-bombed.</summary>
        internal static string ReadBodyLimited(HttpListenerRequest request, int maxBytes)
        {
            if (request.ContentLength64 > maxBytes)
                throw new InvalidOperationException("request body too large");

            using var reader = new StreamReader(
                request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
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

        private static void WriteJson(HttpListenerResponse response, int status, object body)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body);
            response.StatusCode = status;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
            response.Close();
        }

        private static void WriteText(HttpListenerResponse response, int status, string body)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(body ?? "");
            response.StatusCode = status;
            response.ContentType = "text/plain; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
            response.Close();
        }

        private sealed class BufferingOutput : ICommandOutput
        {
            private readonly List<string> _lines = new();

            public IReadOnlyList<string> Lines
            {
                get
                {
                    lock (_lines)
                        return _lines.ToArray();
                }
            }

            public void Write(string message)
            {
                lock (_lines)
                    _lines.Add(message ?? "");
            }

            public void WriteError(string message)
            {
                lock (_lines)
                    _lines.Add("✗ " + (message ?? ""));
            }
        }
    }
}
