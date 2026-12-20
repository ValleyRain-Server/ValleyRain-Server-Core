#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using StardewValley;
using Lidgren.Network;

namespace ValleyRain
{
    internal enum FrpState
    {
        NotConfigured,
        Stopped,
        Running,
        Stopping,
        Error
    }

    /// <summary>
    /// Manages a local <c>frpc</c> process for Sakura FRP, generates a config template that
    /// matches the real UDP listen port, and detects when every peer arrives through loopback
    /// (the signature of being behind the FRP tunnel).
    ///
    /// Sakura FRP is a hosted frp service and its panel API is not public, so ValleyRain never
    /// creates tunnels itself — the operator creates the UDP tunnel in the panel, downloads the
    /// generated config, and lets this manager run/supervise <c>frpc</c>.
    /// </summary>
    internal static class FrpManager
    {
        private static readonly object Sync = new();
        private static Process? _process;
        private static FrpState _state = FrpState.NotConfigured;
        private static string _lastError = "";
        private static DateTime? _startedLocal;
        private static bool _intentionalStop;
        private static int _restartPending;
        private static int _lifecycleGeneration;
        private static bool _sakuraMode;
        private static string _sakuraAddress = "";
        private static string _domainAddress = "";
        private static readonly List<string> _recentOutput = new();
        private static readonly Regex BracketedAddress = new(@">>\s*([^<>]{3,80}?)\s*<<", RegexOptions.Compiled);

        /// <summary>True when an access key + tunnel id are configured (Sakura direct mode).</summary>
        public static bool IsSakuraMode =>
            ServerConfig.Current.Frp.SakuraTunnelId > 0 &&
            !string.IsNullOrWhiteSpace(ServerConfig.Current.Frp.SakuraAccessKey);

        public static bool SakuraAccessKeySet =>
            !string.IsNullOrWhiteSpace(ServerConfig.Current.Frp.SakuraAccessKey);

        /// <summary>IP form of the tunnel address reported by Sakura frpc, e.g. 1.2.3.4:10086.</summary>
        public static string SakuraAddress
        {
            get { lock (Sync) return _sakuraAddress; }
        }

        /// <summary>Domain form of the tunnel address reported by Sakura frpc.</summary>
        public static string DomainAddress
        {
            get { lock (Sync) return _domainAddress; }
        }

        /// <summary>Last lines printed by frpc (for the dashboard).</summary>
        public static IReadOnlyList<string> RecentOutput
        {
            get { lock (Sync) return _recentOutput.ToArray(); }
        }

        public static FrpState State
        {
            get { lock (Sync) return _state; }
        }

        public static string LastError
        {
            get { lock (Sync) return _lastError; }
        }

        public static int ProcessId
        {
            get
            {
                lock (Sync)
                {
                    try
                    {
                        return _process != null && !_process.HasExited ? _process.Id : 0;
                    }
                    catch
                    {
                        return 0;
                    }
                }
            }
        }

        /// <summary>Configured frpc, or the frpc bundled under <c>frp/</c> beside the server.</summary>
        public static string ResolveExecutable()
        {
            string configured = ServerConfig.Current.Frp.ExecutablePath;
            if (!string.IsNullOrWhiteSpace(configured))
                return InstanceContext.ResolveShared(configured);

            string bundled = InstanceContext.ResolveShared(Path.Combine("frp", "frpc.exe"));
            return File.Exists(bundled) ? bundled : "";
        }

        public static string ResolveConfigPath() => ResolveInstancePath(ServerConfig.Current.Frp.ConfigPath);

        private static string ResolveInstancePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";
            return InstanceContext.Resolve(value);
        }

        public static void RefreshState()
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            lock (Sync)
            {
                if (_process != null && !_process.HasExited)
                {
                    _state = FrpState.Running;
                    return;
                }
                _state = config.Enabled && ResolveExecutable().Length > 0
                    ? FrpState.Stopped
                    : FrpState.NotConfigured;
            }
        }

        public static void AutoStartIfConfigured()
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            if (!config.Enabled || !config.AutoStart)
                return;

            if (Start(out string message))
                Log.Info("Frp", message);
            else
                Log.Warn("Frp", $"自动启动 frpc 失败：{message}");
        }

        public static bool Start(out string message)
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            lock (Sync)
            {
                if (_process != null && !_process.HasExited)
                {
                    message = "frpc 已在运行。";
                    return true;
                }

                if (!config.Enabled)
                {
                    message = "Frp.Enabled = false，未启用 FRP 功能。";
                    return false;
                }

                string exe = ResolveExecutable();
                string configPath = ResolveConfigPath();
                bool sakura = IsSakuraMode;

                if (exe.Length == 0)
                {
                    message = "未找到 frpc：既未配置 Frp.ExecutablePath，内置 frp/frpc 也不存在。";
                    return false;
                }
                if (!File.Exists(exe))
                {
                    message = $"找不到 frpc 可执行文件：{exe}";
                    return false;
                }
                if (!sakura && !File.Exists(configPath))
                {
                    message = $"找不到 frpc 配置文件：{configPath}。可填写「樱花访问密钥 + 隧道 ID」使用直连模式，或先 frp config save 生成模板。";
                    return false;
                }

                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = exe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                        WorkingDirectory = Path.GetDirectoryName(exe) ?? InstanceContext.SharedRoot
                    };

                    if (sakura)
                    {
                        // Sakura direct mode: frpc pulls the tunnel config from the panel; -n avoids
                        // writing a local config file that would contain the access key.
                        startInfo.ArgumentList.Add("-f");
                        startInfo.ArgumentList.Add($"{config.SakuraAccessKey.Trim()}:{config.SakuraTunnelId}");
                        startInfo.ArgumentList.Add("-n");
                    }
                    else
                    {
                        startInfo.ArgumentList.Add("-c");
                        startInfo.ArgumentList.Add(configPath);
                    }

                    var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                    process.OutputDataReceived += (_, e) => OnFrpcLine(e.Data, false);
                    process.ErrorDataReceived += (_, e) => OnFrpcLine(e.Data, true);
                    process.Exited += (_, _) => HandleExited(process);

                    if (!process.Start())
                    {
                        process.Dispose();
                        message = "frpc 未能启动。";
                        return false;
                    }

                    try
                    {
                        _intentionalStop = false;
                        Interlocked.Increment(ref _lifecycleGeneration);
                        lock (Sync)
                        {
                            _process = process;
                            _sakuraMode = sakura;
                            _sakuraAddress = "";
                            _domainAddress = "";
                            _recentOutput.Clear();
                            _startedLocal = DateTime.Now;
                            _state = FrpState.Running;
                            _lastError = "";
                        }
                        process.BeginOutputReadLine();
                        process.BeginErrorReadLine();
                    }
                    catch
                    {
                        // Do not leave an orphan frpc behind if output hook setup fails.
                        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                        try { process.Dispose(); } catch { }
                        lock (Sync)
                        {
                            if (ReferenceEquals(_process, process))
                                _process = null;
                            _state = FrpState.Stopped;
                        }
                        throw;
                    }

                    message = sakura
                        ? $"樱花 frpc 已启动（PID {process.Id}，隧道 {config.SakuraTunnelId}），等待分配连接地址…"
                        : $"frpc 已启动（PID {process.Id}），配置 {configPath}。";
                }
                catch (Exception ex)
                {
                    _state = FrpState.Error;
                    _lastError = ex.Message;
                    message = $"启动 frpc 失败：{ex.Message}";
                    Log.Warn("Frp", message);
                    return false;
                }

                Log.Info("Frp", message);
                return true;
            }
        }

        private static void OnFrpcLine(string? raw, bool isError)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            string line = raw.TrimEnd();

            lock (Sync)
            {
                _recentOutput.Add(line);
                if (_recentOutput.Count > 80)
                    _recentOutput.RemoveRange(0, _recentOutput.Count - 60);
            }

            Match match = BracketedAddress.Match(line);
            if (match.Success)
            {
                string address = match.Groups[1].Value.Trim();
                if (address.Contains(':'))
                {
                    bool isIp = IsIpAddress(address);
                    lock (Sync)
                    {
                        if (isIp) _sakuraAddress = address;
                        else _domainAddress = address;
                    }
                    Log.Info("Frp", $"连接地址（{(isIp ? "IP" : "域名")}）：{address}");
                }
            }

            if (line.Contains("隧道启动成功"))
                Log.Info("Frp", "隧道启动成功。");

            if (isError || line.Contains("error", StringComparison.OrdinalIgnoreCase))
                Log.Warn("Frp", line);
            else
                Log.Debug("Frp", line);
        }

        private static bool IsIpAddress(string address)
        {
            int colon = address.LastIndexOf(':');
            return colon > 0 && IPAddress.TryParse(address[..colon], out _);
        }

        public static bool Stop(out string message)
        {
            Process? process;
            lock (Sync)
            {
                process = _process;
                _intentionalStop = true;
                Interlocked.Increment(ref _lifecycleGeneration);
                if (process != null && !process.HasExited)
                    _state = FrpState.Stopping;
            }

            if (process == null)
            {
                lock (Sync)
                {
                    _state = FrpState.Stopped;
                    _process = null;
                }
                message = "frpc 未在运行。";
                return true;
            }

            bool exited = false;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    exited = process.WaitForExit(5000);
                }
                else
                {
                    exited = true;
                }

                if (!exited)
                {
                    message = "停止 frpc 超时，进程仍在运行。";
                    return false;
                }

                message = "frpc 已停止。";
                return true;
            }
            catch (Exception ex)
            {
                try { exited = process.HasExited; } catch { }
                message = $"停止 frpc 失败：{ex.Message}";
                return false;
            }
            finally
            {
                if (exited)
                {
                    lock (Sync)
                    {
                        if (ReferenceEquals(_process, process))
                            _process = null;
                        _state = FrpState.Stopped;
                    }
                    try { process.Dispose(); } catch { }
                }
            }
        }

        public static bool Restart(out string message)
        {
            Stop(out _);
            Thread.Sleep(300);
            return Start(out message);
        }

        private static void HandleExited(Process process)
        {
            int exitCode = -1;
            try { exitCode = process.ExitCode; } catch { }

            bool intentional;
            int generation;
            lock (Sync)
            {
                if (!ReferenceEquals(_process, process))
                    return;
                _process = null;
                _state = FrpState.Stopped;
                intentional = _intentionalStop;
                _intentionalStop = false;
                generation = _lifecycleGeneration;
            }
            try { process.Dispose(); } catch { }

            Log.Warn("Frp", $"frpc 已退出（退出码 {exitCode}）。");

            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            if (intentional || !config.Enabled || !config.RestartOnExit)
                return;

            if (Interlocked.CompareExchange(ref _restartPending, 1, 0) != 0)
                return;

            int delay = Math.Max(0, config.RestartDelaySeconds);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (delay > 0)
                    Thread.Sleep(delay * 1000);
                Interlocked.Exchange(ref _restartPending, 0);
                lock (Sync)
                {
                    if (_intentionalStop || _lifecycleGeneration != generation)
                        return;
                }
                if (!ServerConfig.Current.Frp.Enabled)
                    return;
                if (!Start(out string message))
                    Log.Warn("Frp", $"自动重启 frpc 失败：{message}");
            });
        }

        /// <summary>True when at least one peer is connected and every peer arrives from loopback.</summary>
        public static bool AllPeersLoopback(HeadlessGameServer? server)
        {
            if (server == null || server.ActivePeerCount == 0)
                return false;

            foreach (var pair in server.ActivePeers)
            {
                IPEndPoint? endpoint = pair.Value.RemoteEndPoint;
                if (endpoint == null)
                    continue;
                if (!IPAddress.IsLoopback(endpoint.Address))
                    return false;
            }

            return true;
        }

        public static string BuildTemplate()
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            int localPort = config.LocalPort > 0 ? config.LocalPort : ServerConfig.Current.Network.Port;
            int remotePort = config.RemotePort > 0 ? config.RemotePort : localPort;
            int nodePort = config.NodePort > 0 ? config.NodePort : 7000;
            string nodeHost = string.IsNullOrWhiteSpace(config.NodeHost) ? "<节点地址>" : config.NodeHost;
            string token = string.IsNullOrWhiteSpace(config.Token) ? "<节点 Token>" : config.Token;
            string type = config.TunnelType;

            bool ini = ResolveConfigPath().EndsWith(".ini", StringComparison.OrdinalIgnoreCase);
            return ini
                ? BuildIni(nodeHost, nodePort, token, type, config.LocalAddress, localPort, remotePort)
                : BuildToml(nodeHost, nodePort, token, type, config.LocalAddress, localPort, remotePort);
        }

        private static string BuildToml(string nodeHost, int nodePort, string token, string type,
            string localAddress, int localPort, int remotePort)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# ValleyRain 生成的 frpc 配置模板（TOML）");
            sb.AppendLine("# 1) 先在樱花面板创建一条 UDP 隧道，拿到节点地址、服务器端口与 Token。");
            sb.AppendLine("# 2) 把下面的 <节点地址>/<节点 Token> 换成面板上的值。");
            sb.AppendLine("# 3) 访问密码/TOTP 在樱花面板或启动器里开启，frpc 配置本身不包含它。");
            sb.AppendLine();
            sb.AppendLine($"serverAddr = \"{nodeHost}\"");
            sb.AppendLine($"serverPort = {nodePort}");
            sb.AppendLine();
            sb.AppendLine("[auth]");
            sb.AppendLine($"token = \"{token}\"");
            sb.AppendLine();
            sb.AppendLine("[[proxies]]");
            sb.AppendLine("name = \"valleyrain\"");
            sb.AppendLine($"type = \"{type}\"");
            sb.AppendLine($"localIP = \"{localAddress}\"");
            sb.AppendLine($"localPort = {localPort}");
            sb.AppendLine($"remotePort = {remotePort}");
            return sb.ToString();
        }

        private static string BuildIni(string nodeHost, int nodePort, string token, string type,
            string localAddress, int localPort, int remotePort)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# ValleyRain 生成的 frpc 配置模板（INI）");
            sb.AppendLine("# 1) 先在樱花面板创建一条 UDP 隧道，拿到节点地址、服务器端口与 Token。");
            sb.AppendLine("# 2) 把下面的 <节点地址>/<节点 Token> 换成面板上的值。");
            sb.AppendLine("# 3) 访问密码/TOTP 在樱花面板或启动器里开启，frpc 配置本身不包含它。");
            sb.AppendLine();
            sb.AppendLine("[common]");
            sb.AppendLine($"server_addr = {nodeHost}");
            sb.AppendLine($"server_port = {nodePort}");
            sb.AppendLine($"token = {token}");
            sb.AppendLine();
            sb.AppendLine("[valleyrain]");
            sb.AppendLine($"type = {type}");
            sb.AppendLine($"local_ip = {localAddress}");
            sb.AppendLine($"local_port = {localPort}");
            sb.AppendLine($"remote_port = {remotePort}");
            return sb.ToString();
        }

        public static string StatusText(HeadlessGameServer? server)
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            var sb = new StringBuilder();
            string stateText = State switch
            {
                FrpState.Running => $"运行中（PID {ProcessId}）",
                FrpState.Stopping => "正在停止",
                FrpState.Stopped => "已停止",
                FrpState.Error => $"错误：{LastError}",
                _ => "未配置"
            };

            string exe = ResolveExecutable();
            bool sakura = IsSakuraMode;

            sb.AppendLine($"樱花FRP：{(config.Enabled ? "已启用" : "未启用")}，frpc 状态：{stateText}");
            sb.AppendLine($"  模式：{(sakura ? $"樱花直连（隧道 {config.SakuraTunnelId}）" : "自定义 frpc 配置")}");
            sb.AppendLine($"  可执行文件：{(exe.Length > 0 ? exe + (File.Exists(exe) ? "（存在）" : "（不存在）") : "（未找到内置 frpc，且未配置路径）")}");

            if (sakura)
            {
                sb.AppendLine($"  访问密钥：{(SakuraAccessKeySet ? "已设置" : "未设置")}");
                string address = SakuraAddress.Length > 0 ? SakuraAddress : DomainAddress;
                sb.AppendLine($"  连接地址：{(address.Length > 0 ? address : "等待 frpc 分配…")}");
            }
            else
            {
                sb.AppendLine($"  配置文件：{ResolveConfigPath()}{(File.Exists(ResolveConfigPath()) ? "（存在）" : "（不存在）")}");
                int localPort = config.LocalPort > 0 ? config.LocalPort : ServerConfig.Current.Network.Port;
                int remotePort = config.RemotePort > 0 ? config.RemotePort : localPort;
                sb.AppendLine($"  隧道：{config.TunnelType} {config.LocalAddress}:{localPort} -> 节点 {config.NodeHost}:{config.NodePort} 远程端口 {remotePort}");
            }

            if (config.DetectLoopback && AllPeersLoopback(server))
            {
                sb.AppendLine("  检测：所有在线连接都来自 127.0.0.1，确认流量经过 FRP 隧道。");
                sb.AppendLine("        本服白名单按玩家 ID/名字判断，不受 FRP 影响；但基于真实 IP 的封禁/限流会失效。");
            }

            return sb.ToString().TrimEnd();
        }

        public static string DoctorText(HeadlessGameServer? server)
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            var sb = new StringBuilder();

            sb.AppendLine("FRP 自检：");

            if (!config.Enabled)
                sb.AppendLine("  • Frp.Enabled = false：启动 frpc 前需开启（或在 WebUI 点「启动」）。");

            string exe = ResolveExecutable();
            if (exe.Length == 0)
                sb.AppendLine("  • 未找到 frpc：内置 frp/frpc 缺失，且未配置 Frp.ExecutablePath。");
            else if (!File.Exists(exe))
                sb.AppendLine($"  • 找不到 frpc 可执行文件：{exe}");

            if (IsSakuraMode)
            {
                sb.AppendLine($"  • 樱花直连模式：隧道 {config.SakuraTunnelId}，访问密钥{(SakuraAccessKeySet ? "已设置" : "未设置")}");
                if (!SakuraAccessKeySet)
                    sb.AppendLine("  • 缺少访问密钥：在樱花面板复制后填入。");
                if (config.SakuraTunnelId <= 0)
                    sb.AppendLine("  • 隧道 ID 无效。");

                string address = SakuraAddress.Length > 0 ? SakuraAddress : DomainAddress;
                if (address.Length > 0)
                    sb.AppendLine($"  • 当前连接地址：{address}");

                sb.AppendLine("  • 直连模式无需本地配置文件：frpc 会从樱花服务器拉取隧道配置，访问密钥不会落盘。");
                sb.AppendLine("  • 在樱花面板把隧道类型设为 udp、本地端口设为服务端 UDP 监听端口。");
            }
            else
            {
                if (!File.Exists(ResolveConfigPath()))
                    sb.AppendLine($"  • 找不到 frpc 配置文件：{ResolveConfigPath()}（可填写访问密钥+隧道 ID 使用直连，或 frp config save 生成模板）。");

                if (config.TunnelType != "udp")
                    sb.AppendLine($"  • 隧道类型为 {config.TunnelType}：星露谷联机使用 UDP，请把 Frp.TunnelType 设为 udp。");

                if (config.LocalPort > 0 && config.LocalPort != ServerConfig.Current.Network.Port)
                    sb.AppendLine($"  • Frp.LocalPort={config.LocalPort} 与 Network.Port={ServerConfig.Current.Network.Port} 不一致：隧道会转发到错误端口。");

                if (config.RemotePort <= 0)
                    sb.AppendLine("  • Frp.RemotePort 未填写：模板会用本地端口作占位，请在面板固定远程端口后再宣传。");
            }

            if (AllPeersLoopback(server))
                sb.AppendLine("  • 检测到所有连接来自 127.0.0.1：已处于 FRP 后。基于真实 IP 的封禁/限流会失效，请改用玩家 ID 识别。");

            sb.AppendLine("  UDP 提醒：会话空闲超时通常短于游戏心跳，客户端需保持发包；弱网下延迟抖动可能更明显。");
            sb.AppendLine("  建议：选同区域节点以降低 RTT；在面板开启访问认证，否则公网任何人都能连入。");
            return sb.ToString().TrimEnd();
        }
    }
}
