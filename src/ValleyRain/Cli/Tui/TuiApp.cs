using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using ValleyRain.Smapi;

namespace ValleyRain.Cli.Tui
{
    /// <summary>
    /// Full-screen operator dashboard: status bar, player list, log tail and a command line.
    ///
    /// The simulation thread keeps running untouched; this class only reads
    /// <see cref="TuiData"/> snapshots and pushes command lines into
    /// <see cref="ConsoleCommandReader.Enqueue"/>, so no game state is touched from the UI.
    /// </summary>
    internal static class TuiApp
    {
        private const string Reverse = "\u001b[7m";

        private enum Focus
        {
            Input,
            Players,
            Logs
        }

        private enum Overlay
        {
            None,
            Help,
            Actions,
            Plugins,
            Mods,
            Settings,
            Saves,
            PluginLogs,
            PluginConfig,
            PluginInstall,
            ModInstall
        }

        private static readonly string[] ActionLabels =
        {
            "查看详情（who）",
            "踢出服务器（kick）",
            "封禁 IP（ban）",
            "给予物品（give）"
        };

        private static readonly object renderSync = new();
        private static readonly TuiScreen screen = new();
        private static readonly TuiInputReader input = new();
        private static readonly List<string> history = new();
        private static readonly StringBuilder buffer = new();

        private static Thread? renderThread;
        private static volatile bool running;
        private static long startedAtMs;

        private static Focus focus = Focus.Input;
        private static Overlay overlay = Overlay.None;
        private static int selectedPlayer;
        private static int actionIndex;
        private static int logScroll;
        private static LogLevel logFilter = LogLevel.Info;
        private static int contentHeight = 20;
        private static int historyIndex;
        private static string draft = "";
        private static string status = "";
        private static long statusUntilMs;
        private static string pendingConfirm = "";

        /// <summary>Set when the operator switches the interface mode to CLI from inside the TUI.</summary>
        private static volatile bool exitToConsole;
        private static string? pendingEditorPath;
        private static bool editorActive;

        // 插件页 / 设置页状态（只在渲染线程读写）
        private static int pluginIndex;
        private static string pluginDeleteConfirm = "";
        private static string[] pluginLogLines = Array.Empty<string>();
        private static string pluginLogTitle = "";
        private static int pluginLogScroll;
        private static string pluginOverlayName = "";
        /// <summary>Which page the log overlay returns to (plugin list or mod list).</summary>
        private static Overlay logReturnOverlay = Overlay.Plugins;
        /// <summary>Selected row on the SMAPI mod page.</summary>
        private static int modIndex;
        private static IReadOnlyList<TuiData.ConfigEntry> pluginConfigEntries = Array.Empty<TuiData.ConfigEntry>();
        private static int pluginConfigIndex;
        private static bool pluginConfigEditing;
        private static string pluginConfigEditText = "";
        private static string pluginInstallText = "";
        private static string modInstallText = "";
        private static int settingsIndex;
        private static bool settingsEditing;
        private static string settingsEditText = "";
        private static bool settingsSearching;
        private static string settingsSearchText = "";
        private static string settingsFilter = "";
        private static int settingsTabIndex;
        private static readonly List<(int Start, int End, int Index)> settingsTabHits = new();
        private static readonly Dictionary<int, int> settingsRowHits = new();

        private sealed class SettingsTabDef
        {
            public SettingsTabDef(string shortLabel, string title, params string[] groups)
            {
                ShortLabel = shortLabel;
                Title = title;
                Groups = groups;
            }

            public string ShortLabel { get; }
            public string Title { get; }
            public string[] Groups { get; }
        }

        private static readonly SettingsTabDef[] SettingsTabs =
        {
            new("网络", "网络与远程", ServerSettings.GroupNetwork, ServerSettings.GroupRemote, ServerSettings.GroupFrp),
            new("世界", "世界与主机", ServerSettings.GroupWorld),
            new("模拟", "游戏模拟", ServerSettings.GroupSimulation, ServerSettings.GroupRuntime),
            new("界面", "界面与日志", ServerSettings.GroupInterface),
            new("插件", "插件配置", ServerSettings.GroupPlugins),
            new("维护", "备份与维护", ServerSettings.GroupBackup, ServerSettings.GroupAccess,
                ServerSettings.GroupDiagnostics, ServerSettings.GroupUpdate, ServerSettings.GroupMaintenance)
        };

        // 存档页状态（只在渲染线程读写；列表每 2 秒刷新一次，避免逐帧 IO）
        private static int savesIndex;
        private static string savesDeleteConfirm = "";
        private static List<SaveSelection.SaveInfo> savesList = new();
        private static long savesLoadedMs;
        private static string savesRoot = "";

        public static bool IsActive { get; private set; }

        // ---------------------------------------------------------------- lifecycle

        /// <summary>
        /// Starts the dashboard when configured and possible. <c>--no-tui</c> always wins,
        /// <c>--tui</c> forces it (useful for recording); otherwise <c>Console.Tui</c> decides.
        /// </summary>
        public static bool TryStart(string[] args, ServerConfig config)
        {
            bool enabled = config.Console.Tui;
            bool forcedOn = HasFlag(args, "--tui");
            bool forcedOff = HasFlag(args, "--no-tui");

            if (forcedOff)
                enabled = false;
            else if (forcedOn)
                enabled = true;

            if (!enabled)
                return false;

            if (IsServerCore() && !forcedOn)
            {
                Log.Info("TUI", "Server Core detected; using plain console logs (pass --tui to force the dashboard).");
                return false;
            }

            bool capable = Terminal.IsInteractive && !Console.IsInputRedirected && Terminal.UseColor;
            if (!capable && !forcedOn)
            {
                Log.Info("TUI", "Full-screen dashboard needs an interactive colour terminal; using plain logs.");
                return false;
            }

            try
            {
                Start();
                return true;
            }
            catch (Exception ex)
            {
                Abort();
                Log.Warn("TUI", $"Could not start the dashboard ({ex.Message}); falling back to plain logs.");
                return false;
            }
        }

        private static bool IsServerCore()
        {
            if (!OperatingSystem.IsWindows())
                return false;

            try
            {
                using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine
                    .OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                string? installationType = key?.GetValue("InstallationType") as string;
                return installationType != null &&
                       installationType.Contains("Server Core", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void Start()
        {
            // Keep the uptime meaningful when the dashboard is re-opened from CLI mode.
            if (startedAtMs == 0)
                startedAtMs = Environment.TickCount64;

            try
            {
                Terminal.Sink = new Sink();
                Log.EntryWritten += OnLogEntry;
                screen.Enter();
                input.Start();

                running = true;
                renderThread = new Thread(RenderLoop)
                {
                    IsBackground = true,
                    Name = "TUI"
                };
                renderThread.Start();
                IsActive = true;
            }
            catch
            {
                Abort();
                throw;
            }
        }

        /// <summary>Best-effort teardown used when startup fails halfway through.</summary>
        private static void Abort()
        {
            running = false;
            IsActive = false;
            try { Log.EntryWritten -= OnLogEntry; } catch { }
            Terminal.Sink = null;
            try { input.Stop(); } catch { }
            try { screen.Exit(); } catch { }
        }

        /// <summary>
        /// Best-effort terminal restoration for process-exit / unhandled-exception paths where
        /// taking renderSync could deadlock. Safe to call from any thread.
        /// </summary>
        internal static void EmergencyRestoreTerminal()
        {
            running = false;
            IsActive = false;
            try { input.Stop(); } catch { }
            try { screen.Exit(); } catch { }
            try { Terminal.Sink = null; } catch { }
        }

        /// <summary>Restores the normal console. Safe to call more than once.</summary>
        public static void Stop()
        {
            bool editorWasActive;
            lock (renderSync)
            {
                if (!IsActive)
                    return;

                IsActive = false;
                running = false;
                editorWasActive = editorActive;
                Log.EntryWritten -= OnLogEntry;
                Terminal.Sink = null;
                input.Stop();
                screen.Exit();
            }

            // While the external editor owns the terminal, printing the log tail would corrupt it.
            if (!editorWasActive)
                DumpTail(12);
        }

        /// <summary>
        /// Leaves the dashboard and hands the console to the plain command reader.
        /// Used when the interface mode is switched to CLI at runtime; the server keeps running.
        /// </summary>
        public static void RequestExitToConsole()
        {
            if (IsActive)
                exitToConsole = true;
        }

        private static void StopToConsole()
        {
            exitToConsole = false;
            overlay = Overlay.None;
            settingsEditing = false;
            settingsEditText = "";
            settingsSearching = false;
            settingsSearchText = "";
            settingsFilter = "";
            pluginDeleteConfirm = "";
            savesDeleteConfirm = "";
            Stop();

            Console.WriteLine();
            Console.WriteLine("已切换到 CLI 模式，服务器继续运行。");
            Console.WriteLine("输入 help 查看命令；按 F6 回到 TUI 模式。");
            ConsoleCommandReader.Start(Program.CommandRegistry.AllNames);
        }

        /// <summary>F6: leave the dashboard for the plain command line and persist the choice.</summary>
        private static void SwitchToConsole()
        {
            ConsoleCommandReader.Enqueue("config set Console.Tui CLI");
            RequestExitToConsole();
        }

        private static void DumpTail(int count)
        {
            try
            {
                LogEntryEventArgs[] all = TuiData.LogsSnapshot();
                int from = Math.Max(0, all.Length - count);
                if (from >= all.Length)
                    return;

                Console.WriteLine();
                for (int i = from; i < all.Length; i++)
                {
                    foreach (string line in all[i].Text.Replace("\r", "").Split('\n'))
                        Console.WriteLine(Style.Strip(line));
                }
                Console.WriteLine();
            }
            catch
            {
            }
        }

        private static void OnLogEntry(LogEntryEventArgs entry) => TuiData.AppendLog(entry);

        private sealed class Sink : IConsoleSink
        {
            public void WriteLine(string text) => TuiData.AppendConsole(text);
        }

        // ---------------------------------------------------------------- render loop

        private static void RenderLoop()
        {
            while (running)
            {
                try
                {
                    lock (renderSync)
                    {
                        if (!running)
                            break;

                        screen.Measure();
                        while (input.TryRead(out TuiInputEvent ev))
                            Handle(ev);

                        Render();
                    }
                }
                catch (Exception ex)
                {
                    status = "界面渲染失败：" + ex.Message;
                    statusUntilMs = long.MaxValue;
                }

                string? editorPath = Interlocked.Exchange(ref pendingEditorPath, null);
                if (editorPath != null && running)
                    RunEditorExclusive(editorPath);

                if (exitToConsole)
                {
                    StopToConsole();
                    return;
                }

                Thread.Sleep(80);
            }
        }

        private static void RunEditorExclusive(string relative)
        {
            lock (renderSync)
            {
                if (!running)
                    return;
                screen.ClearSelection();
                input.Stop();
                screen.Exit();
                editorActive = true;
            }

            string message;
            bool ok;
            try
            {
                ok = TextEditorLauncher.RunTui(InstanceContext.Root, relative, out message, () => running);
            }
            finally
            {
                lock (renderSync)
                {
                    editorActive = false;
                    if (running)
                    {
                        screen.Enter();
                        input.Start();
                        screen.Invalidate();
                    }
                }
            }

            overlay = Overlay.None;
            status = ok ? message : "文本编辑器：" + message;
            statusUntilMs = Environment.TickCount64 + 5000;
        }

        private static void Render()
        {
            int width = screen.Width;
            int height = screen.Height;
            int leftWidth = Math.Clamp((int)(width * 0.34), 30, 46);
            int rightWidth = Math.Max(10, width - leftWidth - 1);

            int contentTop = 3;
            int contentBottom = height - 4;
            contentHeight = Math.Max(1, contentBottom - contentTop + 1);
            int inputRow = height - 2;
            int hintRow = height - 1;

            var rows = new string[height];
            TuiData.Snapshot snapshot = TuiData.Current;
            TuiData.PlayerRow? selected = SelectedPlayer(snapshot);

            rows[0] = BuildStatusBar(snapshot, width);
            rows[1] = Style.Paint(new string('─', width), Style.Gray);
            rows[2] = BuildPanelHeaders(snapshot, leftWidth, rightWidth);

            string[] logLines = BuildLogLines();
            string[] playerLines = BuildPlayerLines(snapshot, leftWidth);

            int maxScroll = Math.Max(0, logLines.Length - contentHeight);
            logScroll = Math.Clamp(logScroll, 0, maxScroll);

            for (int i = 0; i < contentHeight; i++)
            {
                string left = i < playerLines.Length ? playerLines[i] : "";
                string right = "";

                int index = logLines.Length - contentHeight - logScroll + i;
                if (index >= 0 && index < logLines.Length)
                    right = logLines[index];

                rows[contentTop + i] = TuiText.Fit(left, leftWidth)
                                     + Style.Paint("│", Style.Gray)
                                     + TuiText.Fit(right, rightWidth);
            }

            rows[height - 3] = Style.Paint(new string('─', width), Style.Gray);

            int promptWidth = Style.VisibleWidth(Prompt);
            string inputText = TuiText.Truncate(buffer.ToString(), Math.Max(1, width - promptWidth - 2));
            rows[inputRow] = TuiText.Fit(Prompt + inputText, width);

            rows[hintRow] = BuildHintBar(width);

            if (overlay == Overlay.Plugins)
                DrawPluginPage(rows, width, height, snapshot);
            else if (overlay == Overlay.Mods)
                DrawModPage(rows, width, height, snapshot);
            else if (overlay == Overlay.Settings)
                DrawSettingsPage(rows, width, height, snapshot);
            else if (overlay == Overlay.Saves)
                DrawSavesPage(rows, width, height);
            else if (overlay == Overlay.PluginLogs)
                DrawPluginLogs(rows, width, height);
            else if (overlay == Overlay.PluginConfig)
                DrawPluginConfig(rows, width, height);
            else if (overlay == Overlay.PluginInstall)
                DrawPluginInstall(rows, width, height);
            else if (overlay == Overlay.ModInstall)
                DrawModInstall(rows, width, height);

            if (overlay == Overlay.Help)
                DrawHelp(rows, width, height);
            else if (overlay == Overlay.Actions && selected != null)
                DrawActions(rows, width, height, selected);

            bool showCursor = overlay == Overlay.None && focus == Focus.Input;
            int cursorColumn = Math.Min(width - 1, promptWidth + Style.VisibleWidth(inputText));

            if (pluginConfigEditing)
            {
                string editPrompt = Style.Paint("配置", Style.Bold, Style.Cyan) + Style.Paint("> ", Style.Gray);
                string editText = TuiText.Truncate(pluginConfigEditText, Math.Max(1, width - Style.VisibleWidth(editPrompt) - 2));
                rows[inputRow] = TuiText.Fit(editPrompt + editText, width);
                rows[hintRow] = TuiText.Fit(
                    Style.Paint("Enter 写入 config.json（之后按 r 重载插件生效）· Esc 取消 · 直接输入 JSON 或文本", Style.Gray), width);
                showCursor = true;
                cursorColumn = Math.Min(width - 1, Style.VisibleWidth(editPrompt) + Style.VisibleWidth(editText));
            }

            if (overlay == Overlay.PluginInstall)
            {
                string installPrompt = Style.Paint("安装", Style.Bold, Style.Cyan) + Style.Paint("> ", Style.Gray);
                string installText = TuiText.Truncate(pluginInstallText, Math.Max(1, width - Style.VisibleWidth(installPrompt) - 2));
                rows[inputRow] = TuiText.Fit(installPrompt + installText, width);
                showCursor = true;
                cursorColumn = Math.Min(width - 1, Style.VisibleWidth(installPrompt) + Style.VisibleWidth(installText));
            }

            if (overlay == Overlay.ModInstall)
            {
                string modPrompt = Style.Paint("mod", Style.Bold, Style.Cyan) + Style.Paint("> ", Style.Gray);
                string modText = TuiText.Truncate(modInstallText, Math.Max(1, width - Style.VisibleWidth(modPrompt) - 2));
                rows[inputRow] = TuiText.Fit(modPrompt + modText, width);
                showCursor = true;
                cursorColumn = Math.Min(width - 1, Style.VisibleWidth(modPrompt) + Style.VisibleWidth(modText));
            }

            if (settingsEditing)
            {
                string editPrompt = Style.Paint("设置", Style.Bold, Style.Cyan) + Style.Paint("> ", Style.Gray);
                string editText = TuiText.Truncate(settingsEditText, Math.Max(1, width - Style.VisibleWidth(editPrompt) - 2));
                rows[inputRow] = TuiText.Fit(editPrompt + editText, width);
                rows[hintRow] = TuiText.Fit(
                    Style.Paint("Enter 保存并应用 · Esc 取消 · 数值/文本可直接输入", Style.Gray), width);
                showCursor = true;
                cursorColumn = Math.Min(width - 1, Style.VisibleWidth(editPrompt) + Style.VisibleWidth(editText));
            }

            if (settingsSearching)
            {
                string searchPrompt = Style.Paint("搜索", Style.Bold, Style.Cyan) + Style.Paint("> ", Style.Gray);
                string searchText = TuiText.Truncate(settingsSearchText, Math.Max(1, width - Style.VisibleWidth(searchPrompt) - 2));
                rows[inputRow] = TuiText.Fit(searchPrompt + searchText, width);
                rows[hintRow] = TuiText.Fit(
                    Style.Paint("输入关键词即时过滤（键 / 名称 / 分组）· Enter 保留过滤 · Esc 清除过滤", Style.Gray), width);
                showCursor = true;
                cursorColumn = Math.Min(width - 1, Style.VisibleWidth(searchPrompt) + Style.VisibleWidth(searchText));
            }

            screen.Render(rows, inputRow, cursorColumn, showCursor);
        }

        private static string Prompt => Style.Paint("vrs", Style.Bold, Style.Green) + Style.Paint("> ", Style.Gray);

        private static string BuildStatusBar(TuiData.Snapshot snapshot, int width)
        {
            var sb = new StringBuilder();
            sb.Append(' ').Append(Style.Paint("ValleyRain", Style.Bold, Style.BrightWhite));
            sb.Append(Style.Paint($" v{Banner.Version}", Style.Gray));
            sb.Append(Style.Paint("  │  ", Style.Gray));

            string clock = snapshot.ClockRunning ? Style.Paint("●", Style.BrightGreen) : Style.Paint("○", Style.Gray);
            sb.Append(clock).Append(' ').Append(Style.Paint($"在线 {snapshot.Online}/{snapshot.MaxFarmhands}", Style.BrightWhite));
            sb.Append(Style.Paint("  │  ", Style.Gray));
            sb.Append(Style.Paint(string.IsNullOrEmpty(snapshot.Calendar) ? "世界加载中…" : snapshot.Calendar, Style.BrightWhite));
            sb.Append(Style.Paint("  │  ", Style.Gray));
            sb.Append(Style.Paint("运行 ", Style.Gray)).Append(Uptime());

            if (snapshot.Tps > 0)
            {
                sb.Append(Style.Paint("  │  ", Style.Gray));
                sb.Append(Style.Paint("TPS ", Style.Gray)).Append(Style.Paint(snapshot.Tps.ToString("0.0", CultureInfo.InvariantCulture), Style.BrightWhite));
            }

            sb.Append(Style.Paint("  │  ", Style.Gray));
            sb.Append(Style.Paint("内存 ", Style.Gray)).Append(Style.Paint(MemoryMb(), Style.BrightWhite));

            string right = Style.Paint("F1 帮助 · F2 插件 · F3 设置 · F5 存档 · F6 CLI · F7 WebUI · F8 mods ", Style.Gray);
            int rightWidth = Style.VisibleWidth(right);
            return TuiText.Fit(sb.ToString(), Math.Max(0, width - rightWidth)) + right;
        }

        private static string BuildPanelHeaders(TuiData.Snapshot snapshot, int leftWidth, int rightWidth)
        {
            string playerMarker = focus == Focus.Players ? Style.Paint("▶ ", Style.Cyan) : "  ";
            string playerHeader = playerMarker + Style.Paint("玩家", Style.Bold, Style.BrightWhite)
                                + Style.Paint($" {snapshot.Players.Count}/{snapshot.MaxFarmhands}", Style.Gray);

            string logMarker = focus == Focus.Logs ? Style.Paint("▶ ", Style.Cyan) : "  ";
            string logHeader = logMarker + Style.Paint("日志", Style.Bold, Style.BrightWhite)
                             + Style.Paint($" ≥{FilterName(logFilter)}", Style.Gray);

            return TuiText.Fit(playerHeader, leftWidth)
                 + Style.Paint("│", Style.Gray)
                 + TuiText.Fit(logHeader, rightWidth);
        }

        private static string[] BuildPlayerLines(TuiData.Snapshot snapshot, int leftWidth)
        {
            if (snapshot.Players.Count == 0)
                return new[] { Style.Paint("  暂无在线玩家", Style.Gray) };

            var lines = new string[snapshot.Players.Count];
            int nameWidth = Math.Max(6, leftWidth - 30);

            for (int i = 0; i < snapshot.Players.Count; i++)
            {
                TuiData.PlayerRow player = snapshot.Players[i];
                string marker = player.IsHost ? "◆" : "●";
                string ping = player.IsHost ? "host" : player.PingMs < 0 ? "—" : player.PingMs + "ms";
                string text = $"  {marker} {TuiText.Fit(player.Name, nameWidth)} "
                            + $"{TuiText.Fit(player.Location, 12)} {ping,6}";

                if (i == selectedPlayer)
                    text = Style.Paint(text, Reverse, Style.Bold);
                else if (player.IsHost)
                    text = Style.Paint(text, Style.Cyan);

                lines[i] = text;
            }
            return lines;
        }

        private static string[] BuildLogLines()
        {
            LogEntryEventArgs[] entries = TuiData.LogsSnapshot();
            var lines = new List<string>(entries.Length + 16);

            foreach (LogEntryEventArgs entry in entries)
            {
                if (entry.Level < logFilter)
                    continue;

                foreach (string line in entry.Text.Replace("\r", "").Split('\n'))
                    lines.Add(line);
            }

            return lines.ToArray();
        }

        private static string BuildHintBar(int width)
        {
            string hints = overlay switch
            {
                Overlay.Plugins => "↑↓ 选择 · Enter/e 启用禁用 · r 热重载 · l 日志 · c 配置 · i 安装 · d 删除 · Esc 返回",
                Overlay.Mods => "↑↓ 选择 · Enter/e 启用禁用 · i 安装 mod · l 日志 · d 依赖图 · Esc 返回 · F8 关闭",
                Overlay.PluginLogs => "↑↓/PgUp/PgDn 滚动 · Home/End 首尾 · Esc 返回",
                Overlay.PluginConfig => "↑↓ 选择 · Enter 修改 · Esc 返回插件页",
                Overlay.PluginInstall => "输入本地路径或 http(s) 链接 · Enter 安装 · Esc 返回插件页",
                Overlay.ModInstall => "输入 Nexus 尾号（如 19508）、Nexus 页面链接或 Nexus:123 / CurseForge:123 · Enter 安装 · Esc 返回",
                Overlay.Settings => "Tab/←→ 切换标签 · ↑↓ 选择 · Enter/再次点击 修改 · / 搜索 · 左键拖选/右键复制 · Esc 返回",
                Overlay.Saves => "↑↓ 选择 · Enter 设为启动世界 · b 备份 · d 删除 · r 刷新 · Esc 返回",
                _ => focus switch
                {
                    Focus.Players => "↑↓ 选择 · Enter 操作 · Esc 回到输入 · F4 切换面板 · F6 CLI · F7 WebUI · F1 帮助",
                    Focus.Logs => "↑↓ 滚动 · PgUp/PgDn 翻页 · Home/End 首尾 · f 过滤级别 · F7 WebUI · Esc 回到输入",
                    _ => "Enter 执行 · Tab 补全 · F7 WebUI · F9 编辑器 · F6 CLI · 左键拖选/右键复制"
                }
            };

            long now = Environment.TickCount64;
            string left = now < statusUntilMs && !string.IsNullOrEmpty(status)
                ? Style.Paint(status, Style.BrightYellow)
                : Style.Paint(hints, Style.Gray);

            string right = Style.Paint("Ctrl+C 退出 ", Style.Gray);
            int rightWidth = Style.VisibleWidth(right);
            return TuiText.Fit(left, Math.Max(0, width - rightWidth)) + right;
        }

        // ---------------------------------------------------------------- overlays

        private static void DrawHelp(string[] rows, int width, int height)
        {
            string[] lines =
            {
                "快捷键",
                "  F1 帮助   F2 插件页   F3 设置页   F4 切换焦点   F5 存档页",
                "  F6 TUI⇄CLI   F7 打开 WebUI   F8 SMAPI mod 页   F9 文本编辑器",
                "  Ctrl+L 重绘屏幕   Ctrl+C 保存并退出服务端",
                "",
                "输入行",
                "  Enter 执行   Tab 补全   ↑/↓ 历史   Ctrl+U 清空   Ctrl+W 删除单词",
                "  命令：plugins … 管理插件，config set <键> <值> 修改设置",
                "  内置文本编辑器：输入 edit [文件]（默认 config.json），或按 F9 编辑 config.json",
                "",
                "面板",
                "  玩家：↑/↓ 选择   Enter 操作   Esc 回输入",
                "  日志：↑/↓ 滚动   PgUp/PgDn 翻页   Home/End 首尾   f 过滤级别",
                "",
                "设置页",
                "  Tab / ←→ / 数字 1-6 或点击标签切换分类   ↑/↓ 选择   Enter 或再次点击修改   / 全局搜索",
                "",
                "鼠标",
                "  点击面板切换焦点 / 点击玩家行 / 日志区滚轮",
                "  左键按住拖选任意文字，右键复制选区；无选区时右键复制当前命令行/所在行",
                "  设置页：点击标签切换分类，点击条目选中，再次点击或 Enter 修改",
                "",
                "提示：命令与游戏内聊天使用同一套注册表，按 Enter 后在大厅线程执行。"
            };

            DrawBox(rows, width, height, "帮助", lines);
        }

        private static void DrawActions(string[] rows, int width, int height, TuiData.PlayerRow player)
        {
            var lines = new List<string>(ActionLabels.Length + 3)
            {
                Style.Paint($"目标：{player.Name}  ({player.Location})", Style.Gray),
                ""
            };

            for (int i = 0; i < ActionLabels.Length; i++)
            {
                bool disabled = player.IsHost && i != 0;
                string prefix = i == actionIndex ? "▶ " : "  ";
                string label = $"{prefix}{ActionLabels[i]}";
                if (disabled)
                    label = Style.Paint(label + "（对房主不可用）", Style.Gray);
                else if (i == actionIndex)
                    label = Style.Paint(label, Reverse, Style.Bold);

                lines.Add(label);
            }

            if (!string.IsNullOrEmpty(pendingConfirm))
                lines.Add(Style.Paint("再次按 Enter 确认，Esc 取消。", Style.BrightYellow));
            else
                lines.Add(Style.Paint("↑↓ 选择 · Enter 执行 · Esc 取消", Style.Gray));

            DrawBox(rows, width, height, "玩家操作", lines);
        }

        // ---------------------------------------------------------------- pages

        private static void DrawPluginPage(string[] rows, int width, int height, TuiData.Snapshot snapshot)
        {
            int top = 3;
            int bottom = height - 4;
            int contentHeight = Math.Max(1, bottom - top + 1);
            int leftWidth = Math.Clamp((int)(width * 0.44), 36, 56);
            int rightWidth = Math.Max(10, width - leftWidth - 1);

            IReadOnlyList<TuiData.PluginRow> plugins = snapshot.Plugins;
            pluginIndex = Math.Clamp(pluginIndex, 0, Math.Max(0, plugins.Count - 1));
            if (pluginIndex >= plugins.Count)
                pluginIndex = 0;

            rows[2] = TuiText.Fit(
                "  " + Style.Paint("插件", Style.Bold, Style.BrightWhite)
                + Style.Paint($"  {plugins.Count} 个 · {PluginHost.RootDirectory}", Style.Gray), width);

            int loaded = plugins.Count(p => p.Status == PluginStatus.Loaded);
            int disabled = plugins.Count(p => p.Status == PluginStatus.Disabled);
            int failed = plugins.Count(p => p.Status == PluginStatus.Failed);

            var left = new List<string>
            {
                Style.Paint($"  已启用 {loaded} · 已禁用 {disabled} · 失败 {failed}", Style.Gray)
            };

            if (!PluginHost.LoadingEnabled)
                left.Add(Style.Paint("  插件系统已在设置中关闭（下次启动生效）", Style.Yellow));
            if (plugins.Count == 0)
                left.Add(Style.Paint("  未发现插件包（.vsp）", Style.Gray));

            for (int i = 0; i < plugins.Count; i++)
            {
                TuiData.PluginRow plugin = plugins[i];
                string marker = plugin.Status switch
                {
                    PluginStatus.Loaded => Style.Paint("●", Style.BrightGreen),
                    PluginStatus.Disabled => Style.Paint("○", Style.Gray),
                    _ => Style.Paint("✖", Style.BrightRed)
                };
                string version = string.IsNullOrWhiteSpace(plugin.Version) ? "" : " v" + plugin.Version;
                string text = $"  {marker} {TuiText.Fit(plugin.Name + version, leftWidth - 6)}";

                if (i == pluginIndex)
                    text = Style.Paint(text, Reverse, Style.Bold);

                left.Add(text);
            }

            TuiData.PluginRow? selected = plugins.Count > 0 ? plugins[pluginIndex] : null;
            List<string> right = PluginDetailLines(selected, pluginIndex, plugins.Count);

            for (int i = 0; i < contentHeight; i++)
            {
                string leftLine = i < left.Count ? left[i] : "";
                string rightLine = i < right.Count ? right[i] : "";
                rows[top + i] = TuiText.Fit(leftLine, leftWidth)
                              + Style.Paint("│", Style.Gray)
                              + TuiText.Fit(rightLine, rightWidth);
            }
        }

        private static List<string> PluginDetailLines(TuiData.PluginRow? plugin, int index, int total)
        {
            var lines = new List<string>();
            if (plugin == null)
            {
                lines.Add(Style.Paint("  没有可显示的插件。", Style.Gray));
                lines.Add("");
                lines.Add(Style.Paint("  把 .vsp 插件包放到插件目录后执行 plugins reload all，", Style.Gray));
                lines.Add(Style.Paint("  或重启服务端。", Style.Gray));
                return lines;
            }

            string status = plugin.Status switch
            {
                PluginStatus.Loaded => Style.Paint("已启用", Style.BrightGreen),
                PluginStatus.Disabled => Style.Paint("已禁用", Style.Yellow),
                _ => Style.Paint("加载失败", Style.BrightRed)
            };

            lines.Add("  " + Style.Paint(plugin.Name, Style.Bold, Style.BrightWhite) + Style.Paint("  v" + plugin.Version, Style.Gray));
            lines.Add("  状态：" + status);
            if (plugin.IsBundle)
                lines.Add("  包名：" + plugin.PackageName + "（多插件包）");
            if (!string.IsNullOrWhiteSpace(plugin.Author))
                lines.Add("  作者：" + plugin.Author);
            if (!string.IsNullOrWhiteSpace(plugin.Folder))
                lines.Add("  目录名：" + plugin.Folder);
            if (!string.IsNullOrWhiteSpace(plugin.SourcePath))
                lines.Add("  插件包：" + plugin.SourcePath);
            if (!string.IsNullOrWhiteSpace(plugin.DataPath))
                lines.Add("  数据目录：" + plugin.DataPath);
            lines.Add("  权限：" + (string.IsNullOrWhiteSpace(plugin.Permissions)
                ? "未声明（全部允许）"
                : plugin.Permissions));
            if (!string.IsNullOrWhiteSpace(plugin.UpdateUrl))
                lines.Add("  更新地址：" + plugin.UpdateUrl);
            if (!string.IsNullOrWhiteSpace(plugin.Commands))
                lines.Add("  命令：" + plugin.Commands);
            if (plugin.TaskCount > 0)
                lines.Add("  定时任务：" + plugin.TaskCount + " 个");

            IPluginMetrics metrics = PluginMetrics.SnapshotOrEmpty(plugin.Name);
            if (metrics.LoadMilliseconds > 0 || metrics.EventCount > 0 ||
                metrics.CommandCount > 0 || metrics.TaskRuns > 0)
            {
                lines.Add("  运行：" + PluginMetrics.Describe(metrics));
            }
            if (!string.IsNullOrWhiteSpace(metrics.LastError))
                lines.Add(Style.Paint($"  最后错误（{metrics.LastErrorAt:HH:mm:ss}）：{metrics.LastError}", Style.Gray));

            if (!string.IsNullOrWhiteSpace(plugin.Dependencies))
                lines.Add("  依赖：" + plugin.Dependencies);
            if (!string.IsNullOrWhiteSpace(plugin.Description))
                lines.Add("  说明：" + plugin.Description);
            if (!string.IsNullOrWhiteSpace(plugin.Error))
                lines.Add(Style.Paint("  错误：" + plugin.Error, Style.BrightRed));
            lines.Add("");
            lines.Add(Style.Paint($"  {index + 1}/{total} · Enter/e 启用禁用 · r 热重载 · l 日志 · c 配置 · i 安装 · d 删除", Style.Gray));
            if (!string.IsNullOrEmpty(pluginDeleteConfirm) &&
                string.Equals(pluginDeleteConfirm, plugin.Name, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add(Style.Paint("  再按一次 d 确认删除插件包（数据目录保留）", Style.BrightYellow));
            }

            return lines;
        }

        private static void DrawModPage(string[] rows, int width, int height, TuiData.Snapshot snapshot)
        {
            int top = 3;
            int bottom = height - 4;
            int contentHeight = Math.Max(1, bottom - top + 1);
            int leftWidth = Math.Clamp((int)(width * 0.44), 36, 56);
            int rightWidth = Math.Max(10, width - leftWidth - 1);

            IReadOnlyList<TuiData.ModRow> mods = snapshot.Mods;
            if (mods.Count > 0)
                modIndex = Math.Clamp(modIndex, 0, mods.Count - 1);
            else
                modIndex = 0;

            rows[2] = TuiText.Fit(
                "  " + Style.Paint("SMAPI mod", Style.Bold, Style.BrightWhite)
                + Style.Paint($"  {mods.Count} 个 · {SmapiModHost.ModsRoot}", Style.Gray), width);

            int loaded = mods.Count(mod => mod.Loaded);
            int disabled = mods.Count(mod => !mod.Loaded && mod.Disabled);
            int failed = mods.Count - loaded - disabled;

            var left = new List<string>
            {
                Style.Paint($"  已加载 {loaded} · 已禁用 {disabled} · 失败 {failed}", Style.Gray)
            };

            if (!SmapiModHost.LayerEnabled)
                left.Add(Style.Paint("  SMAPI 兼容层未启用（Smapi.Enabled=false）", Style.Yellow));
            if (mods.Count == 0)
                left.Add(Style.Paint("  未发现 mod：把 mod 文件夹放到 mods/ 下（需含 manifest.json）", Style.Gray));

            for (int i = 0; i < mods.Count; i++)
            {
                TuiData.ModRow mod = mods[i];
                string marker = mod.Loaded
                    ? Style.Paint("●", Style.BrightGreen)
                    : mod.Disabled ? Style.Paint("○", Style.Gray) : Style.Paint("✖", Style.BrightRed);
                string version = string.IsNullOrWhiteSpace(mod.Version) ? "" : " v" + mod.Version;
                string text = $"  {marker} {TuiText.Fit(mod.Name + version, leftWidth - 6)}";

                if (i == modIndex)
                    text = Style.Paint(text, Reverse, Style.Bold);

                left.Add(text);
            }

            TuiData.ModRow? selected = mods.Count > 0 ? mods[modIndex] : null;
            List<string> right = ModDetailLines(selected, modIndex, mods.Count);

            for (int i = 0; i < contentHeight; i++)
            {
                string leftLine = i < left.Count ? left[i] : "";
                string rightLine = i < right.Count ? right[i] : "";
                rows[top + i] = TuiText.Fit(leftLine, leftWidth)
                              + Style.Paint("│", Style.Gray)
                              + TuiText.Fit(rightLine, rightWidth);
            }
        }

        private static List<string> ModDetailLines(TuiData.ModRow? mod, int index, int total)
        {
            var lines = new List<string>();
            if (mod == null)
            {
                lines.Add(Style.Paint("  没有可显示的 SMAPI mod。", Style.Gray));
                lines.Add("");
                lines.Add(Style.Paint("  目录结构：mods/<Mod>/manifest.json + EntryDll", Style.Gray));
                lines.Add(Style.Paint("  按 i 可输入 Nexus 尾号（如 19508）或页面链接安装；重启服务端后生效。", Style.Gray));
                return lines;
            }

            string status = mod.Loaded
                ? Style.Paint("已加载", Style.BrightGreen)
                : mod.Disabled ? Style.Paint("已禁用", Style.Yellow) : Style.Paint("加载失败", Style.BrightRed);

            lines.Add("  " + Style.Paint(mod.Name, Style.Bold, Style.BrightWhite)
                      + Style.Paint(string.IsNullOrWhiteSpace(mod.Version) ? "" : "  v" + mod.Version, Style.Gray));
            lines.Add("  UniqueID：" + mod.Id);
            lines.Add("  状态：" + status);
            if (!string.IsNullOrWhiteSpace(mod.Author))
                lines.Add("  作者：" + mod.Author);
            if (!string.IsNullOrWhiteSpace(mod.Folder))
                lines.Add("  目录名：" + mod.Folder);
            lines.Add("  路径：" + mod.DirectoryPath);
            lines.Add("  配置：" + (mod.HasConfig ? mod.ConfigPath : "无 config.json（首次读取时生成）"));
            if (!string.IsNullOrWhiteSpace(mod.Commands))
                lines.Add("  命令：" + mod.Commands);

            if (!string.IsNullOrWhiteSpace(mod.Dependencies))
            {
                lines.Add("  依赖：");
                foreach (string dependency in mod.Dependencies.Split(", ", StringSplitOptions.RemoveEmptyEntries))
                    lines.Add("   · " + dependency);
            }
            else
            {
                lines.Add("  依赖：无");
            }

            if (!string.IsNullOrWhiteSpace(mod.Unmet))
                lines.Add(Style.Paint("  未满足：" + mod.Unmet, Style.BrightRed));
            if (!string.IsNullOrWhiteSpace(mod.Error))
                lines.Add(Style.Paint("  错误：" + mod.Error, Style.BrightRed));
            if (!string.IsNullOrWhiteSpace(mod.Description))
                lines.Add("  说明：" + mod.Description);

            lines.Add("");
            lines.Add(Style.Paint($"  {index + 1}/{total} · Enter/e 启用禁用（重启生效） · d 依赖图 · l 日志", Style.Gray));
            return lines;
        }

        private static void DrawSettingsPage(string[] rows, int width, int height, TuiData.Snapshot snapshot)
        {
            int top = 4;
            int bottom = height - 4;
            int contentHeight = Math.Max(1, bottom - top + 1);

            settingsTabHits.Clear();
            settingsRowHits.Clear();
            settingsTabIndex = Math.Clamp(settingsTabIndex, 0, Math.Max(0, SettingsTabs.Length - 1));

            IReadOnlyList<SettingSnapshot> all = snapshot.Settings;
            IReadOnlyList<SettingSnapshot> settings = FilteredSettings(all);
            settingsIndex = Math.Clamp(settingsIndex, 0, Math.Max(0, settings.Count - 1));
            if (settingsIndex >= settings.Count)
                settingsIndex = 0;

            // 标签栏（第 2 行）：记录每个标签的可见列范围，供鼠标点击命中使用。
            var tabBar = new StringBuilder();
            tabBar.Append("  ");
            int cursor = 2;
            for (int t = 0; t < SettingsTabs.Length; t++)
            {
                if (t > 0)
                {
                    tabBar.Append(Style.Paint("│", Style.Gray));
                    cursor++;
                }

                string label = $" {SettingsTabs[t].ShortLabel} ";
                int labelWidth = Style.VisibleWidth(label);
                bool active = t == settingsTabIndex && string.IsNullOrWhiteSpace(settingsFilter);
                tabBar.Append(active
                    ? Style.Paint(label, Reverse, Style.Bold)
                    : Style.Paint(label, t == settingsTabIndex ? Style.Cyan : Style.Gray));
                settingsTabHits.Add((cursor, cursor + labelWidth - 1, t));
                cursor += labelWidth;
            }
            rows[2] = TuiText.Fit(tabBar.ToString(), width);

            SettingSnapshot? selected = settings.Count > 0 ? settings[settingsIndex] : null;
            string hint = selected == null || string.IsNullOrWhiteSpace(selected.Hint)
                ? ""
                : "  ·  " + selected.Hint;

            int hotCount = settings.Count(setting => !setting.NeedsRestart && setting.Kind != SettingKind.ReadOnly);
            int restartCount = settings.Count(setting => setting.NeedsRestart);
            string title = string.IsNullOrWhiteSpace(settingsFilter)
                ? SettingsTabs.Length > 0 ? SettingsTabs[settingsTabIndex].Title : "设置"
                : "全局搜索";
            string summary = string.IsNullOrWhiteSpace(settingsFilter)
                ? $"{settings.Count} 项 · 热生效 {hotCount} · 需重启 {restartCount}"
                : $"{settings.Count}/{all.Count} 项 · 过滤「{settingsFilter}」";

            rows[3] = TuiText.Fit(
                "  " + Style.Paint(title, Style.Bold, Style.BrightWhite)
                + Style.Paint($"  {summary}{hint}", Style.Gray), width);

            var lines = new List<string>();
            var lineSettings = new List<int>();
            string? group = null;
            int selectedLine = 0;
            for (int i = 0; i < settings.Count; i++)
            {
                SettingSnapshot setting = settings[i];
                if (!string.Equals(setting.Group, group, StringComparison.Ordinal))
                {
                    group = setting.Group;
                    lines.Add("");
                    lineSettings.Add(-1);
                    lines.Add("  " + Style.Paint("[" + group + "]", Style.Bold, Style.Cyan));
                    lineSettings.Add(-1);
                }

                string restartTag = setting.NeedsRestart ? " " + Style.Paint("需重启", Style.BrightRed) : "";
                string readOnly = setting.Kind == SettingKind.ReadOnly ? " " + Style.Paint("只读", Style.Gray) : "";
                string label = TuiText.Fit(setting.Label, 26);
                string value = TuiText.Fit(DisplayValue(setting), 22);
                string text = $"  {label} {value}{readOnly}{restartTag}";

                if (i == settingsIndex)
                {
                    selectedLine = lines.Count;
                    text = Style.Paint($"▶ {label} {value}", Reverse, Style.Bold) + readOnly + restartTag;
                }

                lines.Add(text);
                lineSettings.Add(i);
            }

            if (settings.Count == 0)
            {
                lines.Add(Style.Paint(
                    all.Count == 0
                        ? "  设置尚未就绪（世界仍在启动）。"
                        : "  没有匹配的设置项：按 / 修改关键词，Esc 清除过滤。",
                    Style.Gray));
                lineSettings.Add(-1);
            }

            int scroll = Math.Clamp(selectedLine - contentHeight / 2, 0, Math.Max(0, lines.Count - contentHeight));
            for (int i = 0; i < contentHeight; i++)
            {
                int index = scroll + i;
                rows[top + i] = TuiText.Fit(index < lines.Count ? lines[index] : "", width);
                if (index < lines.Count && lineSettings[index] >= 0)
                    settingsRowHits[top + i] = lineSettings[index];
            }
        }

        private static string DisplayValue(SettingSnapshot setting)
        {
            if (setting.Key == "Console.Tui")
                return string.Equals(setting.Value, "TUI", StringComparison.OrdinalIgnoreCase) ? "TUI 模式" : "CLI 模式";

            if (setting.Kind == SettingKind.Toggle)
                return setting.Value == "true" ? "开" : "关";
            return setting.Value;
        }

        // ---------------------------------------------------------------- saves page

        private static void DrawSavesPage(string[] rows, int width, int height)
        {
            int top = 3;
            int bottom = height - 4;
            int pageHeight = Math.Max(1, bottom - top + 1);
            int leftWidth = Math.Clamp((int)(width * 0.46), 38, 60);
            int rightWidth = Math.Max(10, width - leftWidth - 1);

            RefreshSaves(force: false);
            savesIndex = savesList.Count == 0 ? 0 : Math.Clamp(savesIndex, 0, savesList.Count - 1);

            SaveSelection.SaveInfo? selected = savesList.Count > 0 ? savesList[savesIndex] : null;
            string active = string.IsNullOrWhiteSpace(SaveManager.ActiveWorldFolder) ? "未加载" : SaveManager.ActiveWorldFolder;

            rows[2] = TuiText.Fit(
                "  " + Style.Paint("存档", Style.Bold, Style.BrightWhite)
                + Style.Paint($"  {savesList.Count} 个 · 当前 {active} · {savesRoot}", Style.Gray), width);

            var left = new List<string>();
            if (savesList.Count == 0)
            {
                left.Add(Style.Paint("  未找到存档。", Style.Gray));
                left.Add("");
                left.Add(Style.Paint("  存档目录：" + savesRoot, Style.Gray));
                left.Add(Style.Paint("  放入世界文件夹后按 r 刷新。", Style.Gray));
            }

            for (int i = 0; i < savesList.Count; i++)
            {
                SaveSelection.SaveInfo save = savesList[i];
                bool isActive = string.Equals(save.FolderName, SaveManager.ActiveWorldFolder, StringComparison.OrdinalIgnoreCase);
                string name = TuiText.Fit(save.FolderName, leftWidth - 14);
                string date = save.WrittenUtc.ToLocalTime().ToString("MM-dd HH:mm");

                string text;
                if (i == savesIndex)
                    text = Style.Paint($"▶ {name} {date}", Reverse, Style.Bold);
                else
                {
                    string marker = isActive ? Style.Paint("◆", Style.BrightGreen) : Style.Paint("·", Style.Gray);
                    text = $"  {marker} {name} {Style.Paint(date, Style.Gray)}";
                }

                left.Add(text);
            }

            List<string> right = SaveDetailLines(selected, savesIndex, savesList.Count);

            for (int i = 0; i < pageHeight; i++)
            {
                string leftLine = i < left.Count ? left[i] : "";
                string rightLine = i < right.Count ? right[i] : "";
                rows[top + i] = TuiText.Fit(leftLine, leftWidth)
                              + Style.Paint("│", Style.Gray)
                              + TuiText.Fit(rightLine, rightWidth);
            }
        }

        private static List<string> SaveDetailLines(SaveSelection.SaveInfo? save, int index, int total)
        {
            var lines = new List<string>();
            if (save == null)
            {
                lines.Add(Style.Paint("  没有可显示的存档。", Style.Gray));
                lines.Add("");
                lines.Add(Style.Paint("  把世界文件夹放到存档目录后按 r 刷新。", Style.Gray));
                return lines;
            }

            bool isActive = string.Equals(save.FolderName, SaveManager.ActiveWorldFolder, StringComparison.OrdinalIgnoreCase);

            lines.Add("  " + Style.Paint(save.FolderName, Style.Bold, Style.BrightWhite)
                + (isActive ? Style.Paint("  当前世界", Style.BrightGreen) : ""));
            lines.Add("  农场：" + save.FarmName + " · 主人：" + save.HostName);
            lines.Add("  日期：" + save.Calendar);
            lines.Add("  保存：" + save.WrittenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            lines.Add("  大小：" + $"{save.SizeBytes / 1024} KB");
            lines.Add("  文件：" + save.DataFile);
            lines.Add("");
            lines.Add(Style.Paint($"  {index + 1}/{total} · Enter 设为启动世界（重启生效）", Style.Gray));
            lines.Add(Style.Paint("  b 立即备份当前世界 · d 删除该存档 · r 刷新", Style.Gray));
            if (isActive)
                lines.Add(Style.Paint("  当前世界不能删除。", Style.Yellow));
            if (!string.IsNullOrEmpty(savesDeleteConfirm) &&
                string.Equals(savesDeleteConfirm, save.FolderName, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add(Style.Paint("  再按一次 d 确认删除（永久删除整个存档目录）", Style.BrightYellow));
            }

            return lines;
        }

        /// <summary>Reloads the save list at most once per two seconds so the render thread stays cheap.</summary>
        private static void RefreshSaves(bool force)
        {
            long now = Environment.TickCount64;
            if (!force && savesLoadedMs != 0 && now - savesLoadedMs < 2000)
                return;

            savesLoadedMs = now;
            try
            {
                savesRoot = ServerConfig.Current.Paths.ResolveSavesRoot();
                savesList = SaveSelection.ListSaves();
            }
            catch
            {
                savesList = new List<SaveSelection.SaveInfo>();
            }
        }

        private static void HandleSavesKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Up:
                    savesIndex = Math.Max(0, savesIndex - 1);
                    savesDeleteConfirm = "";
                    return;
                case TuiKey.Down:
                    savesIndex = Math.Min(Math.Max(0, savesList.Count - 1), savesIndex + 1);
                    savesDeleteConfirm = "";
                    return;
                case TuiKey.PageUp:
                    savesIndex = Math.Max(0, savesIndex - 10);
                    savesDeleteConfirm = "";
                    return;
                case TuiKey.PageDown:
                    savesIndex = Math.Min(Math.Max(0, savesList.Count - 1), savesIndex + 10);
                    savesDeleteConfirm = "";
                    return;
                case TuiKey.Home:
                    savesIndex = 0;
                    savesDeleteConfirm = "";
                    return;
                case TuiKey.End:
                    savesIndex = Math.Max(0, savesList.Count - 1);
                    savesDeleteConfirm = "";
                    return;
                case TuiKey.Escape:
                    overlay = Overlay.None;
                    savesDeleteConfirm = "";
                    return;
                case TuiKey.Enter:
                    UseSelectedSave();
                    return;
                case TuiKey.Character:
                    switch (char.ToLowerInvariant(ev.Character))
                    {
                        case 'r':
                            RefreshSaves(force: true);
                            status = "存档列表已刷新。";
                            statusUntilMs = Environment.TickCount64 + 3000;
                            return;
                        case 'b':
                            SubmitCommand("backup", "已提交：立即备份当前世界");
                            return;
                        case 'd':
                            DeleteSelectedSave();
                            return;
                    }
                    return;
            }
        }

        private static void UseSelectedSave()
        {
            if (savesList.Count == 0)
                return;

            SaveSelection.SaveInfo save = savesList[Math.Clamp(savesIndex, 0, savesList.Count - 1)];
            if (string.Equals(save.FolderName, SaveManager.ActiveWorldFolder, StringComparison.OrdinalIgnoreCase))
            {
                status = $"{save.FolderName} 已经是当前世界。";
                statusUntilMs = Environment.TickCount64 + 4000;
                return;
            }

            SubmitCommand($"saves use {Quote(save.FolderName)}",
                $"已提交：启动世界设为 {save.FolderName}（重启后生效）");
        }

        private static void DeleteSelectedSave()
        {
            if (savesList.Count == 0)
                return;

            SaveSelection.SaveInfo save = savesList[Math.Clamp(savesIndex, 0, savesList.Count - 1)];
            if (string.Equals(save.FolderName, SaveManager.ActiveWorldFolder, StringComparison.OrdinalIgnoreCase))
            {
                status = $"{save.FolderName} 是当前正在运行的世界，不能删除。";
                statusUntilMs = Environment.TickCount64 + 5000;
                return;
            }

            if (!string.Equals(savesDeleteConfirm, save.FolderName, StringComparison.OrdinalIgnoreCase))
            {
                savesDeleteConfirm = save.FolderName;
                status = $"再按一次 d 删除 {save.FolderName}（永久删除整个存档目录）";
                statusUntilMs = Environment.TickCount64 + 6000;
                return;
            }

            savesDeleteConfirm = "";
            SubmitCommand($"saves delete {Quote(save.FolderName)} confirm", $"已提交：删除存档 {save.FolderName}");
        }

        private static void DrawBox(string[] rows, int width, int height, string title, IReadOnlyList<string> lines)
        {
            int boxWidth = Math.Min(width - 4, 74);
            int boxHeight = lines.Count + 2;
            if (boxWidth < 20 || boxHeight > height)
                return;

            int left = Math.Max(0, (width - boxWidth) / 2);
            int top = Math.Max(0, (height - boxHeight) / 2);

            string horizontal = new string('─', boxWidth - 2);
            rows[top] = new string(' ', left) + Style.Paint("╭" + horizontal + "╮", Style.Cyan);
            rows[top] = TuiText.Fit(rows[top], width);

            string titleText = $" {title} ";
            string titleLine = Style.Paint("├" + titleText + new string('─', Math.Max(0, boxWidth - 2 - Style.VisibleWidth(titleText))) + "┤", Style.Cyan);
            rows[top + 1] = TuiText.Fit(new string(' ', left) + titleLine, width);

            for (int i = 0; i < lines.Count; i++)
            {
                string body = Style.Paint("│", Style.Cyan) + " " + TuiText.Fit(lines[i], boxWidth - 4) + " " + Style.Paint("│", Style.Cyan);
                rows[top + 2 + i] = TuiText.Fit(new string(' ', left) + body, width);
            }

            int bottom = top + boxHeight - 1;
            if (bottom < height)
                rows[bottom] = TuiText.Fit(new string(' ', left) + Style.Paint("╰" + horizontal + "╯", Style.Cyan), width);
        }

        // ---------------------------------------------------------------- input handling

        private static void Handle(TuiInputEvent ev)
        {
            if (ev.Key == TuiKey.Mouse)
            {
                HandleMouse(ev);
                return;
            }

            screen.ClearSelection();

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 1)
            {
                if (overlay != Overlay.Help)
                {
                    // F1 is a pure overlay: drop any pending delete/edit state so returning
                    // from help cannot re-trigger a confirmation the operator has forgotten.
                    pendingConfirm = "";
                    pluginDeleteConfirm = "";
                    savesDeleteConfirm = "";
                }
                overlay = overlay == Overlay.Help ? Overlay.None : Overlay.Help;
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 2)
            {
                TogglePage(Overlay.Plugins);
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 3)
            {
                TogglePage(Overlay.Settings);
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 4)
            {
                CycleFocus();
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 5)
            {
                TogglePage(Overlay.Saves);
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 6)
            {
                SwitchToConsole();
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 7)
            {
                OpenInstanceWebUi();
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 8)
            {
                TogglePage(Overlay.Mods);
                return;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 9)
            {
                OpenEditorInTui("config.json");
                return;
            }

            if (ev.Key == TuiKey.Control)
            {
                switch (ev.Character)
                {
                    case 'L':
                        screen.Invalidate();
                        return;
                    case 'C':
                        Program.RequestGracefulShutdown("Ctrl+C");
                        return;
                }
            }

            if (overlay == Overlay.Help)
            {
                if (ev.Key == TuiKey.Escape)
                    overlay = Overlay.None;
                return;
            }

            if (overlay == Overlay.Plugins)
            {
                HandlePluginKeys(ev);
                return;
            }

            if (overlay == Overlay.Mods)
            {
                HandleModKeys(ev);
                return;
            }

            if (overlay == Overlay.Settings)
            {
                HandleSettingsKeys(ev);
                return;
            }

            if (overlay == Overlay.Saves)
            {
                HandleSavesKeys(ev);
                return;
            }

            if (overlay == Overlay.PluginLogs)
            {
                HandlePluginLogKeys(ev);
                return;
            }

            if (overlay == Overlay.PluginConfig)
            {
                HandlePluginConfigKeys(ev);
                return;
            }

            if (overlay == Overlay.PluginInstall)
            {
                HandlePluginInstallKeys(ev);
                return;
            }

            if (overlay == Overlay.ModInstall)
            {
                HandleModInstallKeys(ev);
                return;
            }

            if (overlay == Overlay.Actions)
            {
                HandleActionKeys(ev);
                return;
            }

            if (ev.Key == TuiKey.Escape)
            {
                if (focus == Focus.Input)
                    buffer.Clear();
                else
                    focus = Focus.Input;
                return;
            }

            switch (focus)
            {
                case Focus.Input:
                    HandleInputKeys(ev);
                    break;
                case Focus.Players:
                    HandlePlayerKeys(ev);
                    break;
                case Focus.Logs:
                    HandleLogKeys(ev);
                    break;
            }
        }

        private static void HandleInputKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Character:
                    buffer.Append(ev.Character);
                    return;

                case TuiKey.Backspace:
                    if (buffer.Length > 0)
                        buffer.Length--;
                    return;

                case TuiKey.Enter:
                    Submit();
                    return;

                case TuiKey.Tab:
                    Complete();
                    return;

                case TuiKey.Up:
                    RecallHistory(-1);
                    return;

                case TuiKey.Down:
                    RecallHistory(1);
                    return;

                case TuiKey.Control:
                    if (ev.Character == 'U')
                        buffer.Clear();
                    else if (ev.Character == 'W')
                        DeleteLastWord();
                    return;
            }
        }

        private static void HandlePlayerKeys(TuiInputEvent ev)
        {
            if (ev.Key == TuiKey.Up)
            {
                selectedPlayer = Math.Max(0, selectedPlayer - 1);
                pendingConfirm = "";
            }
            else if (ev.Key == TuiKey.Down)
            {
                selectedPlayer = Math.Min(Math.Max(0, TuiData.Current.Players.Count - 1), selectedPlayer + 1);
                pendingConfirm = "";
            }
            else if (ev.Key == TuiKey.Enter)
            {
                if (SelectedPlayer(TuiData.Current) == null)
                    return;
                actionIndex = 0;
                pendingConfirm = "";
                overlay = Overlay.Actions;
            }
            else if (ev.Key == TuiKey.Tab)
            {
                CycleFocus();
            }
        }

        private static void HandleLogKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Up:
                    logScroll++;
                    return;
                case TuiKey.Down:
                    logScroll = Math.Max(0, logScroll - 1);
                    return;
                case TuiKey.PageUp:
                    logScroll += contentHeight;
                    return;
                case TuiKey.PageDown:
                    logScroll = Math.Max(0, logScroll - contentHeight);
                    return;
                case TuiKey.Home:
                    logScroll = int.MaxValue;
                    return;
                case TuiKey.End:
                    logScroll = 0;
                    return;
                case TuiKey.Character:
                    if (ev.Character == 'f' || ev.Character == 'F')
                        CycleFilter();
                    return;
                case TuiKey.Tab:
                    CycleFocus();
                    return;
            }
        }

        private static void HandleActionKeys(TuiInputEvent ev)
        {
            TuiData.PlayerRow? player = SelectedPlayer(TuiData.Current);
            if (player == null)
            {
                overlay = Overlay.None;
                return;
            }

            switch (ev.Key)
            {
                case TuiKey.Up:
                    actionIndex = Math.Max(0, actionIndex - 1);
                    pendingConfirm = "";
                    return;
                case TuiKey.Down:
                    actionIndex = Math.Min(ActionLabels.Length - 1, actionIndex + 1);
                    pendingConfirm = "";
                    return;
                case TuiKey.Escape:
                    overlay = Overlay.None;
                    pendingConfirm = "";
                    return;
                case TuiKey.Enter:
                    RunAction(player);
                    return;
            }
        }

        private static void RunAction(TuiData.PlayerRow player)
        {
            string name = player.Name.Contains(' ') ? "\"" + player.Name + "\"" : player.Name;

            if (player.IsHost && actionIndex != 0)
            {
                status = "机器人房主不能执行该操作。";
                statusUntilMs = Environment.TickCount64 + 4000;
                return;
            }

            switch (actionIndex)
            {
                case 0:
                    EnqueueCommand($"who {name}", player);
                    return;

                case 1:
                    if (!Confirm($"kick {name}", "踢出"))
                        return;
                    EnqueueCommand($"kick {name}", player);
                    return;

                case 2:
                    if (!Confirm($"ban {name}", "封禁"))
                        return;
                    EnqueueCommand($"ban {name}", player);
                    return;

                case 3:
                    buffer.Clear().Append($"give {name} ");
                    focus = Focus.Input;
                    overlay = Overlay.None;
                    status = $"补全物品 ID 后按 Enter：give {name} <itemId> [count]";
                    statusUntilMs = Environment.TickCount64 + 5000;
                    return;
            }
        }

        private static bool Confirm(string command, string label)
        {
            if (pendingConfirm == command)
                return true;

            pendingConfirm = command;
            status = $"再次按 Enter 确认{label}，Esc 取消。";
            statusUntilMs = Environment.TickCount64 + 5000;
            return false;
        }

        private static void EnqueueCommand(string line, TuiData.PlayerRow? player)
        {
            ConsoleCommandReader.Enqueue(line);
            overlay = Overlay.None;
            pendingConfirm = "";
            logScroll = 0;
            focus = Focus.Input;
            status = player == null ? $"已提交：{line}" : $"已提交（{player.Name}）：{line}";
            statusUntilMs = Environment.TickCount64 + 4000;
        }

        // ---------------------------------------------------------------- plugin / settings pages

        private static void TogglePage(Overlay page)
        {
            settingsEditing = false;
            settingsEditText = "";
            settingsSearching = false;
            settingsSearchText = "";
            settingsFilter = "";
            pluginDeleteConfirm = "";
            savesDeleteConfirm = "";

            if (overlay == page)
            {
                overlay = Overlay.None;
                return;
            }

            overlay = page;
            pendingConfirm = "";
            logScroll = 0;

            if (page == Overlay.Saves)
                savesLoadedMs = 0;
        }

        private static void HandlePluginKeys(TuiInputEvent ev)
        {
            IReadOnlyList<TuiData.PluginRow> plugins = TuiData.Current.Plugins;

            switch (ev.Key)
            {
                case TuiKey.Up:
                    pluginIndex = Math.Max(0, pluginIndex - 1);
                    pluginDeleteConfirm = "";
                    return;
                case TuiKey.Down:
                    pluginIndex = Math.Min(Math.Max(0, plugins.Count - 1), pluginIndex + 1);
                    pluginDeleteConfirm = "";
                    return;
                case TuiKey.PageUp:
                    pluginIndex = Math.Max(0, pluginIndex - 10);
                    pluginDeleteConfirm = "";
                    return;
                case TuiKey.PageDown:
                    pluginIndex = Math.Min(Math.Max(0, plugins.Count - 1), pluginIndex + 10);
                    pluginDeleteConfirm = "";
                    return;
                case TuiKey.Home:
                    pluginIndex = 0;
                    pluginDeleteConfirm = "";
                    return;
                case TuiKey.End:
                    pluginIndex = Math.Max(0, plugins.Count - 1);
                    pluginDeleteConfirm = "";
                    return;
                case TuiKey.Escape:
                    overlay = Overlay.None;
                    pluginDeleteConfirm = "";
                    return;
                case TuiKey.Enter:
                    ToggleSelectedPlugin(plugins);
                    return;
                case TuiKey.Character:
                    switch (char.ToLowerInvariant(ev.Character))
                    {
                        case 'e':
                        case ' ':
                            ToggleSelectedPlugin(plugins);
                            return;
                        case 'r':
                            ReloadSelectedPlugin(plugins);
                            return;
                        case 'd':
                            DeleteSelectedPlugin(plugins);
                            return;
                        case 'l':
                            OpenPluginLogs(plugins);
                            return;
                        case 'c':
                            OpenPluginConfig(plugins);
                            return;
                        case 'i':
                            pluginInstallText = "";
                            overlay = Overlay.PluginInstall;
                            return;
                    }
                    return;
            }
        }

        private static void HandleModKeys(TuiInputEvent ev)
        {
            IReadOnlyList<TuiData.ModRow> mods = TuiData.Current.Mods;

            switch (ev.Key)
            {
                case TuiKey.Up:
                    modIndex = Math.Max(0, modIndex - 1);
                    return;
                case TuiKey.Down:
                    modIndex = Math.Min(Math.Max(0, mods.Count - 1), modIndex + 1);
                    return;
                case TuiKey.PageUp:
                    modIndex = Math.Max(0, modIndex - 10);
                    return;
                case TuiKey.PageDown:
                    modIndex = Math.Min(Math.Max(0, mods.Count - 1), modIndex + 10);
                    return;
                case TuiKey.Home:
                    modIndex = 0;
                    return;
                case TuiKey.End:
                    modIndex = Math.Max(0, mods.Count - 1);
                    return;
                case TuiKey.Escape:
                    overlay = Overlay.None;
                    return;
                case TuiKey.Enter:
                    ToggleSelectedMod(mods);
                    return;
                case TuiKey.Character:
                    switch (char.ToLowerInvariant(ev.Character))
                    {
                        case 'e':
                        case ' ':
                            ToggleSelectedMod(mods);
                            return;
                        case 'l':
                            OpenModLogs(mods);
                            return;
                        case 'd':
                            ShowSelectedModDependencies(mods);
                            return;
                        case 'i':
                            modInstallText = "";
                            overlay = Overlay.ModInstall;
                            return;
                    }
                    return;
            }
        }

        private static TuiData.ModRow? SelectedMod(IReadOnlyList<TuiData.ModRow> mods)
        {
            if (mods.Count == 0)
                return null;

            modIndex = Math.Clamp(modIndex, 0, mods.Count - 1);
            return mods[modIndex];
        }

        private static void ToggleSelectedMod(IReadOnlyList<TuiData.ModRow> mods)
        {
            TuiData.ModRow? mod = SelectedMod(mods);
            if (mod == null)
                return;

            // Toggle by the dot-prefix state, not by "loaded": a failed mod is still enabled,
            // and disabling it is the action an operator actually wants there.
            bool enable = mod.Disabled;
            SubmitCommand($"mods {(enable ? "enable" : "disable")} {Quote(mod.Id)}",
                $"已提交：{(enable ? "启用" : "禁用")} mod {mod.Name}（重启后生效）");
        }

        private static void ShowSelectedModDependencies(IReadOnlyList<TuiData.ModRow> mods)
        {
            TuiData.ModRow? mod = SelectedMod(mods);
            if (mod == null)
                return;

            SubmitCommand($"mods deps {Quote(mod.Id)}", $"已提交：查看 {mod.Name} 的依赖图");
        }

        private static void OpenModLogs(IReadOnlyList<TuiData.ModRow> mods)
        {
            TuiData.ModRow? mod = SelectedMod(mods);
            if (mod == null)
                return;

            pluginOverlayName = mod.Id;
            pluginLogLines = TuiData.ReadModLogs(mod.Id);
            pluginLogTitle = $"mod 日志 · {mod.Name}（{pluginLogLines.Length} 行）";
            pluginLogScroll = -1; // -1 = 跟随末尾
            logReturnOverlay = Overlay.Mods;
            overlay = Overlay.PluginLogs;
        }

        private static TuiData.PluginRow? SelectedPlugin(IReadOnlyList<TuiData.PluginRow> plugins)
        {
            if (plugins.Count == 0)
                return null;

            pluginIndex = Math.Clamp(pluginIndex, 0, plugins.Count - 1);
            return plugins[pluginIndex];
        }

        private static void ToggleSelectedPlugin(IReadOnlyList<TuiData.PluginRow> plugins)
        {
            TuiData.PluginRow? plugin = SelectedPlugin(plugins);
            if (plugin == null)
                return;

            bool enable = plugin.Status != PluginStatus.Loaded;
            pluginDeleteConfirm = "";
            SubmitCommand($"plugins {(enable ? "enable" : "disable")} {Quote(plugin.Name)}",
                $"已提交：{(enable ? "启用" : "禁用")}插件 {plugin.Name}");
        }

        private static void ReloadSelectedPlugin(IReadOnlyList<TuiData.PluginRow> plugins)
        {
            TuiData.PluginRow? plugin = SelectedPlugin(plugins);
            if (plugin == null)
                return;

            pluginDeleteConfirm = "";
            SubmitCommand($"plugins reload {Quote(plugin.Name)}", $"已提交：热重载插件 {plugin.Name}");
        }

        private static void DeleteSelectedPlugin(IReadOnlyList<TuiData.PluginRow> plugins)
        {
            TuiData.PluginRow? plugin = SelectedPlugin(plugins);
            if (plugin == null)
                return;

            if (!string.Equals(pluginDeleteConfirm, plugin.Name, StringComparison.OrdinalIgnoreCase))
            {
                pluginDeleteConfirm = plugin.Name;
                status = $"再按一次 d 删除 {plugin.Name}（插件包永久删除，数据目录保留）";
                statusUntilMs = Environment.TickCount64 + 6000;
                return;
            }

            pluginDeleteConfirm = "";
            SubmitCommand($"plugins delete {Quote(plugin.Name)} confirm", $"已提交：删除插件包 {plugin.Name}");
        }

        // ---- 插件日志 / 配置 / 安装浮层（l / c / i）

        private static void OpenPluginLogs(IReadOnlyList<TuiData.PluginRow> plugins)
        {
            TuiData.PluginRow? plugin = SelectedPlugin(plugins);
            if (plugin == null)
                return;

            pluginOverlayName = plugin.Name;
            pluginLogLines = TuiData.ReadPluginLogs(plugin.Name);
            pluginLogTitle = $"插件日志 · {plugin.Name}（{pluginLogLines.Length} 行）";
            pluginLogScroll = -1; // -1 = 跟随末尾
            logReturnOverlay = Overlay.Plugins;
            overlay = Overlay.PluginLogs;
        }

        private static void DrawPluginLogs(string[] rows, int width, int height)
        {
            int visible = Math.Max(4, height - 8);
            int maxScroll = Math.Max(0, pluginLogLines.Length - visible);
            if (pluginLogScroll < 0)
                pluginLogScroll = maxScroll;
            pluginLogScroll = Math.Clamp(pluginLogScroll, 0, maxScroll);

            var lines = new List<string>(visible + 2);
            if (pluginLogLines.Length == 0)
            {
                lines.Add(Style.Paint("  暂无日志：插件还没有输出，或已经被卸载。", Style.Gray));
            }
            else
            {
                for (int i = 0; i < visible; i++)
                {
                    int index = pluginLogScroll + i;
                    lines.Add(index < pluginLogLines.Length ? pluginLogLines[index] : "");
                }
            }

            lines.Add("");
            lines.Add(Style.Paint(
                $"  {Math.Min(pluginLogLines.Length, pluginLogScroll + 1)}-{Math.Min(pluginLogLines.Length, pluginLogScroll + visible)} / {pluginLogLines.Length}" +
                " · ↑↓ PgUp/PgDn 滚动 · Esc 返回", Style.Gray));
            DrawBox(rows, width, height, pluginLogTitle, lines);
        }

        private static void HandlePluginLogKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Up:
                    pluginLogScroll = pluginLogScroll < 0 ? int.MaxValue : Math.Max(0, pluginLogScroll - 1);
                    return;
                case TuiKey.Down:
                    pluginLogScroll = pluginLogScroll < 0 ? -1 : pluginLogScroll + 1;
                    return;
                case TuiKey.PageUp:
                    pluginLogScroll = Math.Max(0, (pluginLogScroll < 0 ? int.MaxValue : pluginLogScroll) - 10);
                    return;
                case TuiKey.PageDown:
                    pluginLogScroll = pluginLogScroll < 0 ? -1 : pluginLogScroll + 10;
                    return;
                case TuiKey.Home:
                    pluginLogScroll = 0;
                    return;
                case TuiKey.End:
                    pluginLogScroll = -1;
                    return;
                case TuiKey.Escape:
                    overlay = logReturnOverlay;
                    return;
            }
        }

        private static void OpenPluginConfig(IReadOnlyList<TuiData.PluginRow> plugins)
        {
            TuiData.PluginRow? plugin = SelectedPlugin(plugins);
            if (plugin == null)
                return;

            pluginOverlayName = plugin.Name;
            pluginConfigEntries = TuiData.ReadPluginConfig(plugin.DataPath);
            pluginConfigIndex = 0;
            pluginConfigEditing = false;
            pluginConfigEditText = "";
            overlay = Overlay.PluginConfig;
        }

        private static void DrawPluginConfig(string[] rows, int width, int height)
        {
            var lines = new List<string>();
            lines.Add(Style.Paint("  插件：" + pluginOverlayName, Style.Bold, Style.BrightWhite));
            lines.Add("");

            if (pluginConfigEntries.Count == 0)
            {
                lines.Add(Style.Paint("  未找到 config.json（插件可能还没有写过配置）。", Style.Gray));
                lines.Add(Style.Paint("  可以先让插件运行一次，或用命令行写入：", Style.Gray));
                lines.Add(Style.Paint($"  plugins config {pluginOverlayName} set <键> <值>", Style.Gray));
            }
            else
            {
                pluginConfigIndex = Math.Clamp(pluginConfigIndex, 0, pluginConfigEntries.Count - 1);
                for (int i = 0; i < pluginConfigEntries.Count; i++)
                {
                    TuiData.ConfigEntry entry = pluginConfigEntries[i];
                    string key = TuiText.Fit(entry.Key, Math.Min(24, Math.Max(8, width / 4)));
                    string value = TuiText.Truncate(entry.Value, Math.Max(8, width / 2));
                    string text = $"  {key} = {value}";
                    lines.Add(i == pluginConfigIndex
                        ? Style.Paint(TuiText.Fit(text, width - 6), Style.OnRed, Style.BrightWhite, Style.Bold)
                        : text);
                }

                lines.Add("");
                lines.Add(Style.Paint("  ↑↓ 选择 · Enter 修改所选键 · Esc 返回 · 改完按 r 热重载插件生效", Style.Gray));
            }

            DrawBox(rows, width, height, "插件配置 · " + pluginOverlayName, lines);
        }

        private static void HandlePluginConfigKeys(TuiInputEvent ev)
        {
            if (pluginConfigEditing)
            {
                switch (ev.Key)
                {
                    case TuiKey.Enter:
                    {
                        if (pluginConfigEntries.Count == 0)
                            return;

                        string key = pluginConfigEntries[Math.Clamp(pluginConfigIndex, 0, pluginConfigEntries.Count - 1)].Key;
                        string value = pluginConfigEditText;
                        pluginConfigEditing = false;
                        pluginConfigEditText = "";
                        SubmitCommand($"plugins config {Quote(pluginOverlayName)} set {Quote(key)} {Quote(value)}",
                            $"已提交：修改 {pluginOverlayName} 的 {key}");
                        return;
                    }

                    case TuiKey.Escape:
                        pluginConfigEditing = false;
                        pluginConfigEditText = "";
                        return;

                    case TuiKey.Backspace:
                        if (pluginConfigEditText.Length > 0)
                            pluginConfigEditText = pluginConfigEditText[..^1];
                        return;

                    case TuiKey.Character:
                        if (!char.IsControl(ev.Character))
                            pluginConfigEditText += ev.Character;
                        return;

                    case TuiKey.Control:
                        if (ev.Character == 'U')
                            pluginConfigEditText = "";
                        return;
                }
                return;
            }

            switch (ev.Key)
            {
                case TuiKey.Up:
                    pluginConfigIndex = Math.Max(0, pluginConfigIndex - 1);
                    return;
                case TuiKey.Down:
                    pluginConfigIndex = Math.Min(Math.Max(0, pluginConfigEntries.Count - 1), pluginConfigIndex + 1);
                    return;
                case TuiKey.Enter:
                {
                    if (pluginConfigEntries.Count == 0)
                        return;
                    pluginConfigIndex = Math.Clamp(pluginConfigIndex, 0, pluginConfigEntries.Count - 1);
                    pluginConfigEditText = UnquoteJson(pluginConfigEntries[pluginConfigIndex].Value);
                    pluginConfigEditing = true;
                    return;
                }
                case TuiKey.Escape:
                    overlay = Overlay.Plugins;
                    return;
            }
        }

        private static void DrawPluginInstall(string[] rows, int width, int height)
        {
            var lines = new List<string>
            {
                Style.Paint("  输入本地 .vsp 路径，或 http(s) 下载链接，按 Enter 安装。", Style.Gray),
                "",
                Style.Paint("  · 本地路径含空格时无需引号（TUI 会自动处理）。", Style.Gray),
                Style.Paint("  · 网络下载在后台进行，完成后会在这里的日志区显示结果。", Style.Gray),
                Style.Paint("  · 安装成功会自动加载；同名插件包需先删除或使用 plugins update。", Style.Gray),
                "",
                Style.Paint("  Esc 取消", Style.Gray)
            };
            DrawBox(rows, width, height, "安装插件包", lines);
        }

        private static void HandlePluginInstallKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Escape:
                    pluginInstallText = "";
                    overlay = Overlay.Plugins;
                    return;

                case TuiKey.Enter:
                    if (string.IsNullOrWhiteSpace(pluginInstallText))
                        return;
                    string source = pluginInstallText.Trim();
                    pluginInstallText = "";
                    SubmitCommand($"plugins install {Quote(source)}", "已提交：安装插件包（结果见日志）");
                    return;

                case TuiKey.Backspace:
                    if (pluginInstallText.Length > 0)
                        pluginInstallText = pluginInstallText[..^1];
                    return;

                case TuiKey.Character:
                    if (!char.IsControl(ev.Character))
                        pluginInstallText += ev.Character;
                    return;

                case TuiKey.Control:
                    if (ev.Character == 'U')
                        pluginInstallText = "";
                    return;
            }
        }

        private static void DrawModInstall(string[] rows, int width, int height)
        {
            var lines = new List<string>
            {
                Style.Paint("  输入 Nexus mod 尾号（如 19508）或页面链接，按 Enter 安装对应 mod。", Style.Gray),
                Style.Paint("  也支持 Nexus:19508 / CurseForge:123 显式指定来源。", Style.Gray),
                "",
                Style.Paint("  · 例：https://www.nexusmods.com/stardewvalley/mods/19508 的尾号就是 19508。", Style.Gray),
                Style.Paint("  · 下载与安装由 mod 市场后台完成，结果见日志区；重启服务端后生效。", Style.Gray),
                Style.Paint("  · CurseForge 数字 ID 请加 CurseForge: 前缀，避免与 Nexus 尾号混淆。", Style.Gray),
                "",
                Style.Paint("  Esc 取消", Style.Gray)
            };
            DrawBox(rows, width, height, "安装 mod（Nexus 尾号 / 链接）", lines);
        }

        private static void HandleModInstallKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Escape:
                    modInstallText = "";
                    overlay = Overlay.Mods;
                    return;

                case TuiKey.Enter:
                    if (string.IsNullOrWhiteSpace(modInstallText))
                        return;
                    string spec = modInstallText.Trim();
                    modInstallText = "";
                    SubmitCommand($"mods install {Quote(spec)}", $"已提交：安装 mod {spec}（结果见日志）");
                    return;

                case TuiKey.Backspace:
                    if (modInstallText.Length > 0)
                        modInstallText = modInstallText[..^1];
                    return;

                case TuiKey.Character:
                    if (!char.IsControl(ev.Character))
                        modInstallText += ev.Character;
                    return;

                case TuiKey.Control:
                    if (ev.Character == 'U')
                        modInstallText = "";
                    return;
            }
        }

        private static string UnquoteJson(string value)
        {
            string text = value ?? "";
            if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            {
                try
                {
                    return JsonSerializer.Deserialize<string>(text) ?? text;
                }
                catch
                {
                    return text.Trim('"');
                }
            }
            return text;
        }

        private static void HandleSettingsKeys(TuiInputEvent ev)
        {
            if (settingsSearching)
            {
                HandleSettingsSearchKeys(ev);
                return;
            }

            if (settingsEditing)
            {
                HandleSettingEditKeys(ev);
                return;
            }

            IReadOnlyList<SettingSnapshot> settings = FilteredSettings(TuiData.Current.Settings);
            switch (ev.Key)
            {
                case TuiKey.Up:
                    settingsIndex = Math.Max(0, settingsIndex - 1);
                    return;
                case TuiKey.Down:
                    settingsIndex = Math.Min(Math.Max(0, settings.Count - 1), settingsIndex + 1);
                    return;
                case TuiKey.PageUp:
                    settingsIndex = Math.Max(0, settingsIndex - 10);
                    return;
                case TuiKey.PageDown:
                    settingsIndex = Math.Min(Math.Max(0, settings.Count - 1), settingsIndex + 10);
                    return;
                case TuiKey.Home:
                    settingsIndex = 0;
                    return;
                case TuiKey.End:
                    settingsIndex = Math.Max(0, settings.Count - 1);
                    return;
                case TuiKey.Tab:
                case TuiKey.Right:
                    SwitchSettingsTab(settingsTabIndex + 1);
                    return;
                case TuiKey.BackTab:
                case TuiKey.Left:
                    SwitchSettingsTab(settingsTabIndex - 1);
                    return;
                case TuiKey.Escape:
                    if (!string.IsNullOrWhiteSpace(settingsFilter))
                    {
                        settingsFilter = "";
                        settingsIndex = 0;
                        return;
                    }
                    overlay = Overlay.None;
                    return;
                case TuiKey.Enter:
                    BeginSettingEdit(settings);
                    return;
                case TuiKey.Character:
                    if (ev.Character == '/')
                    {
                        settingsSearching = true;
                        settingsSearchText = settingsFilter;
                    }
                    else if (ev.Character >= '1' && ev.Character <= '9')
                    {
                        int tab = ev.Character - '1';
                        if (tab < SettingsTabs.Length)
                            SwitchSettingsTab(tab);
                    }
                    return;
            }
        }

        private static void SwitchSettingsTab(int index)
        {
            if (SettingsTabs.Length == 0)
                return;

            int next = ((index % SettingsTabs.Length) + SettingsTabs.Length) % SettingsTabs.Length;
            if (next == settingsTabIndex && string.IsNullOrWhiteSpace(settingsFilter))
                return;

            settingsTabIndex = next;
            settingsIndex = 0;
            settingsFilter = "";
            settingsSearchText = "";
            settingsSearching = false;
            settingsEditing = false;
            settingsEditText = "";
        }

        private static bool GroupBelongsToTab(string group, int tabIndex)
        {
            if (tabIndex == SettingsTabs.Length - 1)
            {
                bool known = SettingsTabs.Any(tab => tab.Groups.Contains(group, StringComparer.Ordinal));
                if (!known)
                    return true;
            }
            return SettingsTabs[tabIndex].Groups.Contains(group, StringComparer.Ordinal);
        }

        /// <summary>Filters by the active tab, or across every tab while a search filter is active.</summary>
        private static IReadOnlyList<SettingSnapshot> FilteredSettings(IReadOnlyList<SettingSnapshot> settings)
        {
            if (!string.IsNullOrWhiteSpace(settingsFilter))
            {
                string filter = settingsFilter.Trim();
                return settings
                    .Where(setting => setting.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                   || setting.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                   || setting.Group.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }

            if (SettingsTabs.Length == 0)
                return settings;

            settingsTabIndex = Math.Clamp(settingsTabIndex, 0, SettingsTabs.Length - 1);
            return settings.Where(setting => GroupBelongsToTab(setting.Group, settingsTabIndex)).ToList();
        }

        private static void HandleSettingsSearchKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Enter:
                    settingsSearching = false;
                    settingsSearchText = "";
                    settingsIndex = 0;
                    return;
                case TuiKey.Escape:
                    settingsSearching = false;
                    settingsSearchText = "";
                    settingsFilter = "";
                    settingsIndex = 0;
                    return;
                case TuiKey.Backspace:
                    if (settingsSearchText.Length > 0)
                    {
                        settingsSearchText = settingsSearchText[..^1];
                        settingsFilter = settingsSearchText;
                        settingsIndex = 0;
                    }
                    return;
                case TuiKey.Control:
                    if (ev.Character == 'U')
                    {
                        settingsSearchText = "";
                        settingsFilter = "";
                        settingsIndex = 0;
                    }
                    return;
                case TuiKey.Character:
                    if (!char.IsControl(ev.Character))
                    {
                        settingsSearchText += ev.Character;
                        settingsFilter = settingsSearchText;
                        settingsIndex = 0;
                    }
                    return;
            }
        }

        private static void BeginSettingEdit(IReadOnlyList<SettingSnapshot> settings)
        {
            if (settings.Count == 0)
                return;

            settingsIndex = Math.Clamp(settingsIndex, 0, settings.Count - 1);
            SettingSnapshot setting = settings[settingsIndex];

            if (setting.Kind == SettingKind.ReadOnly)
            {
                status = string.IsNullOrWhiteSpace(setting.Hint) ? "该项只读。" : setting.Hint;
                statusUntilMs = Environment.TickCount64 + 5000;
                return;
            }

            if (setting.Kind == SettingKind.Toggle || setting.Kind == SettingKind.Choice)
            {
                string[] choices = setting.Kind == SettingKind.Toggle
                    ? new[] { "true", "false" }
                    : setting.Choices;
                if (choices.Length == 0)
                    return;

                int current = Array.FindIndex(choices, choice =>
                    string.Equals(choice, setting.Value, StringComparison.OrdinalIgnoreCase));
                string next = choices[(current + 1 + choices.Length) % choices.Length];
                ApplySetting(setting, next);
                return;
            }

            settingsEditing = true;
            settingsEditText = setting.Value;
        }

        private static void HandleSettingEditKeys(TuiInputEvent ev)
        {
            switch (ev.Key)
            {
                case TuiKey.Enter:
                {
                    IReadOnlyList<SettingSnapshot> settings = FilteredSettings(TuiData.Current.Settings);
                    if (settingsIndex >= 0 && settingsIndex < settings.Count)
                        ApplySetting(settings[settingsIndex], settingsEditText);

                    settingsEditing = false;
                    settingsEditText = "";
                    return;
                }

                case TuiKey.Escape:
                    settingsEditing = false;
                    settingsEditText = "";
                    return;

                case TuiKey.Backspace:
                    if (settingsEditText.Length > 0)
                        settingsEditText = settingsEditText[..^1];
                    return;

                case TuiKey.Character:
                    if (!char.IsControl(ev.Character) && ev.Character != '"')
                        settingsEditText += ev.Character;
                    return;

                case TuiKey.Control:
                    if (ev.Character == 'U')
                        settingsEditText = "";
                    return;
            }
        }

        private static void ApplySetting(SettingSnapshot setting, string value)
        {
            string text = (value ?? "").Replace("\"", "").Trim();
            if (text.Length == 0 && setting.Required)
            {
                status = $"{setting.Key} 不能为空。";
                statusUntilMs = Environment.TickCount64 + 4000;
                return;
            }

            // An empty quoted argument is how the command parser expresses "clear this value".
            string quoted = text.Length == 0 ? "\"\"" : (text.Contains(' ') ? "\"" + text + "\"" : text);
            string suffix = setting.NeedsRestart ? "（重启后生效）" : "";
            SubmitCommand($"config set {setting.Key} {quoted}".TrimEnd(),
                $"已提交：{setting.Key} = {text}{suffix}");
        }

        private static string Quote(string value) => value.Contains(' ') ? "\"" + value + "\"" : value;

        /// <summary>Queues a command for the simulation thread without leaving the current page.</summary>
        private static void SubmitCommand(string line, string message)
        {
            ConsoleCommandReader.Enqueue(line);
            status = message;
            statusUntilMs = Environment.TickCount64 + 4000;
        }

        private static void HandleMouse(TuiInputEvent ev)
        {
            if (ev.Key != TuiKey.Mouse)
                return;

            // TuiInput reports 1-based terminal coordinates; layout code below is 0-based.
            int row = ev.MouseY - 1;
            int column = ev.MouseX - 1;

            // 右键：复制拖选内容；没有选区时复制当前命令行（输入行为空则复制鼠标所在行）。
            if (ev.MouseButton == 2)
            {
                if (ev.MousePressed && !ev.MouseMotion)
                    CopyFromScreen(row, column);
                return;
            }

            // 左键按住拖动：扩展文本选区。
            if (ev.MouseMotion && ev.MouseButton == 0)
            {
                screen.DragSelection(row, column);
                return;
            }

            if (ev.MouseButton == 64 || ev.MouseButton == 65)
            {
                if ((overlay == Overlay.Settings && (settingsEditing || settingsSearching)) ||
                    (overlay == Overlay.PluginConfig && pluginConfigEditing))
                {
                    return;
                }

                int delta = ev.MouseButton == 64 ? -1 : 1;
                if (overlay == Overlay.Plugins)
                {
                    pluginIndex = Math.Max(0, pluginIndex + delta);
                    pluginDeleteConfirm = "";
                }
                else if (overlay == Overlay.Settings)
                {
                    IReadOnlyList<SettingSnapshot> items = FilteredSettings(TuiData.Current.Settings);
                    settingsIndex = Math.Clamp(settingsIndex + delta, 0, Math.Max(0, items.Count - 1));
                }
                else if (overlay == Overlay.Saves)
                {
                    savesIndex = Math.Max(0, savesIndex + delta);
                    savesDeleteConfirm = "";
                }
                else if (row >= 3 && row <= screen.Height - 4)
                {
                    focus = Focus.Logs;
                    if (ev.MouseButton == 64)
                        logScroll += 3;
                    else
                        logScroll = Math.Max(0, logScroll - 3);
                }
                return;
            }

            if (ev.MouseButton != 0 || !ev.MousePressed)
                return;

            screen.BeginSelection(row, column);

            if (settingsEditing || settingsSearching)
                return;

            if (overlay == Overlay.Settings)
            {
                if (row == 2)
                {
                    foreach ((int start, int end, int index) in settingsTabHits)
                    {
                        if (column >= start && column <= end)
                        {
                            SwitchSettingsTab(index);
                            return;
                        }
                    }
                    return;
                }

                if (settingsRowHits.TryGetValue(row, out int hitIndex))
                {
                    if (hitIndex != settingsIndex)
                    {
                        settingsIndex = hitIndex;
                        return;
                    }
                    BeginSettingEdit(FilteredSettings(TuiData.Current.Settings));
                }
                return;
            }

            if (overlay != Overlay.None)
            {
                overlay = Overlay.None;
                pendingConfirm = "";
                return;
            }

            int inputRow = screen.Height - 2;
            if (row == inputRow)
            {
                focus = Focus.Input;
                return;
            }

            if (row < 3 || row > screen.Height - 4)
                return;

            int leftWidth = Math.Clamp((int)(screen.Width * 0.34), 30, 46);
            if (column <= leftWidth)
            {
                focus = Focus.Players;
                int index = row - 3;
                if (index >= 0 && index < TuiData.Current.Players.Count)
                    selectedPlayer = index;
            }
            else
            {
                focus = Focus.Logs;
            }
        }

        private static void CopyFromScreen(int row, int column)
        {
            string text = screen.GetSelectedText();
            if (string.IsNullOrEmpty(text))
                text = buffer.Length > 0 ? buffer.ToString() : screen.GetRowText(row).TrimEnd();

            if (string.IsNullOrEmpty(text))
            {
                status = "没有可复制的文本。";
                statusUntilMs = Environment.TickCount64 + 2500;
                return;
            }

            if (TuiClipboard.TrySetText(text))
            {
                string preview = text.Replace("\r", "").Replace("\n", " ⏎ ");
                if (preview.Length > 40)
                    preview = preview[..40] + "…";
                status = "已复制：" + preview;
            }
            else
            {
                status = "复制失败：无法写入剪贴板。";
            }
            statusUntilMs = Environment.TickCount64 + 3000;
        }

        private static void OpenEditorInTui(string requestedPath)
        {
            if (!TextEditorLauncher.TryResolveFile(InstanceContext.Root, requestedPath, out string relative, out _, out string error))
            {
                status = error;
                statusUntilMs = Environment.TickCount64 + 5000;
                return;
            }

            // The render loop runs the editor outside renderSync so TuiApp.Stop() never blocks on it.
            overlay = Overlay.None;
            pendingEditorPath = relative;
            status = "正在打开内置文本编辑器：" + relative;
            statusUntilMs = Environment.TickCount64 + 5000;
        }

        private static void OpenInstanceWebUi()
        {
            if (!RemoteApi.IsRunning || string.IsNullOrWhiteSpace(RemoteApi.BrowserUrl))
            {
                status = "WebUI 未启用（Remote.Enabled=false 或尚未启动）。";
                statusUntilMs = Environment.TickCount64 + 5000;
                return;
            }

            string url = RemoteApi.BrowserUrl;
            if (WebUiLauncher.Open(url, out string error))
                status = "已打开 WebUI：" + url;
            else
                status = "打开浏览器失败：" + error;
            statusUntilMs = Environment.TickCount64 + 5000;
        }

        // ---------------------------------------------------------------- command line

        private static void Submit()
        {
            string line = buffer.ToString().Trim();
            buffer.Clear();

            if (line.Length == 0)
                return;

            if (line.Equals("edit", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("edit ", StringComparison.OrdinalIgnoreCase))
            {
                string target = line.Length > 4 ? line[4..].Trim().Trim('"') : "config.json";
                OpenEditorInTui(target);
                return;
            }

            if (history.Count == 0 || history[^1] != line)
            {
                history.Add(line);
                if (history.Count > 100)
                    history.RemoveAt(0);
            }
            historyIndex = history.Count;
            draft = "";

            ConsoleCommandReader.Enqueue(line);
            logScroll = 0;
            status = "已提交：" + line;
            statusUntilMs = Environment.TickCount64 + 3000;
        }

        private static void RecallHistory(int direction)
        {
            if (history.Count == 0)
                return;

            if (historyIndex == history.Count)
                draft = buffer.ToString();

            historyIndex = Math.Clamp(historyIndex + direction, 0, history.Count);
            buffer.Clear().Append(historyIndex == history.Count ? draft : history[historyIndex]);
        }

        private static void Complete()
        {
            string text = buffer.ToString();
            if (text.Contains(' '))
                return;

            List<string> matches = Program.CommandRegistry.AllNames()
                .Where(n => n.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (matches.Count == 1)
            {
                buffer.Clear().Append(matches[0]).Append(' ');
                return;
            }

            if (matches.Count > 1)
            {
                string prefix = matches[0];
                foreach (string match in matches.Skip(1))
                {
                    int i = 0;
                    while (i < prefix.Length && i < match.Length &&
                           char.ToLowerInvariant(prefix[i]) == char.ToLowerInvariant(match[i]))
                        i++;
                    prefix = prefix[..i];
                }

                if (prefix.Length > text.Length)
                    buffer.Clear().Append(prefix);
            }
        }

        private static void DeleteLastWord()
        {
            int end = buffer.Length;
            while (end > 0 && buffer[end - 1] == ' ')
                end--;
            while (end > 0 && buffer[end - 1] != ' ')
                end--;
            buffer.Length = end;
        }

        // ---------------------------------------------------------------- helpers

        private static TuiData.PlayerRow? SelectedPlayer(TuiData.Snapshot snapshot)
        {
            if (snapshot.Players.Count == 0)
                return null;

            selectedPlayer = Math.Clamp(selectedPlayer, 0, snapshot.Players.Count - 1);
            return snapshot.Players[selectedPlayer];
        }

        private static void CycleFocus()
        {
            focus = focus switch
            {
                Focus.Input => Focus.Players,
                Focus.Players => Focus.Logs,
                _ => Focus.Input
            };
        }

        private static void CycleFilter()
        {
            logFilter = logFilter switch
            {
                LogLevel.Info => LogLevel.Warn,
                LogLevel.Warn => LogLevel.Error,
                LogLevel.Error => LogLevel.Debug,
                _ => LogLevel.Info
            };
            logScroll = 0;
        }

        private static string FilterName(LogLevel level) => level switch
        {
            LogLevel.Debug => "DEBUG",
            LogLevel.Warn => "WARN",
            LogLevel.Error => "ERROR",
            LogLevel.Fatal => "FATAL",
            LogLevel.Trace => "TRACE",
            _ => "INFO"
        };

        private static string Uptime()
        {
            long elapsed = Environment.TickCount64 - startedAtMs;
            if (elapsed < 0)
                elapsed = 0;

            var span = TimeSpan.FromMilliseconds(elapsed);
            return Style.Paint($"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}", Style.BrightWhite);
        }

        private static string MemoryMb()
        {
            long bytes = GC.GetTotalMemory(forceFullCollection: false);
            return $"{bytes / (1024 * 1024)} MB";
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (string arg in args)
            {
                if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
