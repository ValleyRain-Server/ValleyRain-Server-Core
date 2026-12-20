#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ValleyRain.Cli;
using ValleyRain.Cli.Tui;

namespace ValleyRain
{
    /// <summary>
    /// Multi-instance master dashboard for <c>--panel --tui</c>. Runs alongside the panel HTTP
    /// server and controls every instance under <c>instances/</c> without loading the game.
    /// </summary>
    internal static class PanelTui
    {
        private enum ViewMode
        {
            List,
            Logs,
            PromptNew,
            PromptClone,
            ConfirmDelete,
            Help
        }

        private sealed class Sink : IConsoleSink
        {
            public void WriteLine(string text)
            {
                lock (Sync)
                {
                    Messages.Add(Style.Strip(text ?? ""));
                    while (Messages.Count > 80)
                        Messages.RemoveAt(0);
                }
            }
        }

        private static readonly object Sync = new();
        private static readonly List<string> Messages = new();

        private static TuiScreen screen = new();
        private static TuiInputReader input = new();

        private static List<PanelInstanceInfo> instances = new();
        private static IReadOnlyList<PanelInstanceInfo> lastSnapshot = Array.Empty<PanelInstanceInfo>();
        private static int selectedIndex;
        private static ViewMode viewMode = ViewMode.List;
        private static bool running;
        private static long lastLogMs;
        private static string statusText = "就绪";
        private static bool statusFailed;
        private static volatile bool busy;
        private static string busyLabel = "";

        private static string logId = "";
        private static string logTitle = "";
        private static List<string> logLines = new();
        private static int logScroll;

        private static string promptTitle = "";
        private static string promptLabel = "";
        private static string promptBuffer = "";
        private static string promptCloneFrom = "";
        private static string confirmId = "";
        private static string confirmName = "";

        private static ManualResetEventSlim? stopSignal;

        public static void Run(string[] args, ManualResetEventSlim stop)
        {
            stopSignal = stop;
            screen = new TuiScreen();
            input = new TuiInputReader();
            running = true;
            Terminal.Sink = new Sink();
            screen.Enter();
            input.Start();

            try
            {
                while (running && !stop.IsSet)
                {
                    try
                    {
                        screen.Measure();

                        while (input.TryRead(out TuiInputEvent ev))
                        {
                            if (HandleKey(ev))
                            {
                                running = false;
                                break;
                            }
                        }

                        if (!running || stop.IsSet)
                            break;

                        long now = Environment.TickCount64;
                        if (viewMode == ViewMode.Logs && now - lastLogMs >= 1500)
                            RefreshLogs();
                        RefreshInstances();

                        Render();
                    }
                    catch (Exception ex)
                    {
                        statusText = "界面渲染失败：" + ex.Message;
                    }

                    Thread.Sleep(50);
                }
            }
            finally
            {
                running = false;
                try { input.Stop(); } catch { }
                try { screen.Exit(); } catch { }
                Terminal.Sink = null;
                stop.Set();
            }
        }

        // ------------------------------------------------------------------ data refresh

        private static void RefreshInstances()
        {
            IReadOnlyList<PanelInstanceInfo> snapshot = PanelInstanceCache.Snapshot();
            if (ReferenceEquals(snapshot, lastSnapshot))
                return;
            lastSnapshot = snapshot;
            instances = snapshot.ToList();
            if (instances.Count == 0)
                selectedIndex = 0;
            else if (selectedIndex >= instances.Count)
                selectedIndex = instances.Count - 1;
            else if (selectedIndex < 0)
                selectedIndex = 0;
        }

        private static void RefreshLogs()
        {
            lastLogMs = Environment.TickCount64;
            if (string.IsNullOrWhiteSpace(logId))
                return;
            try
            {
                logLines = PanelHost.ReadInstanceLogTail(logId, 600).ToList();
            }
            catch (Exception ex)
            {
                logLines = new List<string> { "读取日志失败：" + ex.Message };
            }
        }

        // ------------------------------------------------------------------ input

        /// <summary>Returns true when the operator wants to quit the panel.</summary>
        private static bool HandleKey(TuiInputEvent ev)
        {
            if (ev.Key != TuiKey.Mouse)
                screen.ClearSelection();

            if (ev.Key == TuiKey.Control)
            {
                char ctrl = char.ToUpperInvariant(ev.Character);
                if (ctrl == 'C')
                    return true;
                if (ctrl == 'L')
                {
                    screen.Invalidate();
                    return false;
                }
            }

            if (ev.Key == TuiKey.Mouse)
            {
                HandleMouse(ev);
                return false;
            }

            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 7)
            {
                OpenPanelWebUi();
                return false;
            }

            switch (viewMode)
            {
                case ViewMode.Help:
                    if (ev.Key == TuiKey.Escape ||
                        (ev.Key == TuiKey.Character && (ev.Character == '?' || char.ToLowerInvariant(ev.Character) == 'q')) ||
                        (ev.Key == TuiKey.Function && ev.FunctionNumber == 1))
                    {
                        viewMode = ViewMode.List;
                    }
                    return false;
                case ViewMode.PromptNew:
                case ViewMode.PromptClone:
                    HandlePromptKey(ev);
                    return false;
                case ViewMode.ConfirmDelete:
                    HandleConfirmKey(ev);
                    return false;
                case ViewMode.Logs:
                    HandleLogKey(ev);
                    return false;
                default:
                    return HandleListKey(ev);
            }
        }

        private static bool HandleListKey(TuiInputEvent ev)
        {
            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 5)
            {
                PanelInstanceCache.RefreshNow();
                statusText = "已刷新";
                return false;
            }
            if (ev.Key == TuiKey.Function && ev.FunctionNumber == 1 ||
                (ev.Key == TuiKey.Character && ev.Character == '?'))
            {
                viewMode = ViewMode.Help;
                return false;
            }

            if (ev.Key == TuiKey.Home)
            {
                selectedIndex = 0;
                return false;
            }
            if (ev.Key == TuiKey.End)
            {
                selectedIndex = Math.Max(0, instances.Count - 1);
                return false;
            }
            if (ev.Key == TuiKey.PageUp)
            {
                selectedIndex = Math.Max(0, selectedIndex - 5);
                return false;
            }
            if (ev.Key == TuiKey.PageDown)
            {
                selectedIndex = Math.Min(Math.Max(0, instances.Count - 1), selectedIndex + 5);
                return false;
            }

            if (ev.Key == TuiKey.Up || (ev.Key == TuiKey.Character && ev.Character == 'k'))
            {
                if (selectedIndex > 0)
                    selectedIndex--;
                return false;
            }
            if (ev.Key == TuiKey.Down || (ev.Key == TuiKey.Character && ev.Character == 'j'))
            {
                if (selectedIndex < instances.Count - 1)
                    selectedIndex++;
                return false;
            }

            if (ev.Key == TuiKey.Character)
            {
                char ch = char.ToLowerInvariant(ev.Character);
                switch (ch)
                {
                    case 'q':
                        return true;
                    case '?':
                        viewMode = ViewMode.Help;
                        return false;
                    case 'n':
                        OpenPrompt(ViewMode.PromptNew, "新建实例", "实例名称：", "", null);
                        return false;
                    case 'c':
                        OpenClonePrompt();
                        return false;
                    case 'l':
                        OpenLogs();
                        return false;
                    case 'd':
                        OpenDeleteConfirm();
                        return false;
                    case 'r':
                        RestartSelected();
                        return false;
                    case 's':
                        StartSelected();
                        return false;
                    case 'x':
                        StopSelected();
                        return false;
                    case 'e':
                        OpenEditorTui();
                        return false;
                }
            }

            if (ev.Key == TuiKey.Enter)
            {
                PanelInstanceInfo? current = Selected;
                if (current == null)
                    return false;
                if (current.Status == "stopped")
                    StartSelected();
                else
                    OpenLogs();
            }

            return false;
        }

        private static void HandleLogKey(TuiInputEvent ev)
        {
            int page = Math.Max(1, screen.Height - 5);
            switch (ev.Key)
            {
                case TuiKey.Escape:
                    viewMode = ViewMode.List;
                    RefreshInstances();
                    return;
                case TuiKey.Up:
                    if (logScroll > 0) logScroll--;
                    return;
                case TuiKey.Down:
                    logScroll++;
                    return;
                case TuiKey.PageUp:
                    logScroll = Math.Max(0, logScroll - page);
                    return;
                case TuiKey.PageDown:
                    logScroll += page;
                    return;
                case TuiKey.Character:
                {
                    char ch = char.ToLowerInvariant(ev.Character);
                    if (ch == 'q' || ch == 'l')
                    {
                        viewMode = ViewMode.List;
                        RefreshInstances();
                    }
                    else if (ch == 'r')
                    {
                        RefreshLogs();
                        statusText = "已刷新日志";
                    }
                    return;
                }
            }
        }

        private static void HandlePromptKey(TuiInputEvent ev)
        {
            if (ev.Key == TuiKey.Escape)
            {
                viewMode = ViewMode.List;
                return;
            }
            if (ev.Key == TuiKey.Backspace)
            {
                if (promptBuffer.Length > 0)
                    promptBuffer = promptBuffer[..^1];
                return;
            }
            if (ev.Key == TuiKey.Enter)
            {
                string name = promptBuffer.Trim();
                if (name.Length == 0)
                {
                    statusText = "名称不能为空";
                    return;
                }
                string? cloneFrom = viewMode == ViewMode.PromptClone ? promptCloneFrom : null;
                viewMode = ViewMode.List;
                StartAsync(cloneFrom == null ? "正在创建实例…" : "正在复制实例…", () =>
                {
                    if (!PanelHost.TryCreateInstance(name, "", cloneFrom, out InstanceMetadata? meta, out string error))
                        return (false, error);
                    return (true, $"已创建实例「{meta!.Name}」（{meta.Id}）");
                });
                return;
            }
            if (ev.Key == TuiKey.Character && !char.IsControl(ev.Character) && promptBuffer.Length < 60)
                promptBuffer += ev.Character;
        }

        private static void HandleConfirmKey(TuiInputEvent ev)
        {
            bool cancel = ev.Key == TuiKey.Escape ||
                          (ev.Key == TuiKey.Character && char.ToLowerInvariant(ev.Character) == 'n');
            bool accept = ev.Key == TuiKey.Enter ||
                          (ev.Key == TuiKey.Character && char.ToLowerInvariant(ev.Character) == 'y');
            if (cancel)
            {
                viewMode = ViewMode.List;
                return;
            }
            if (!accept)
                return;

            string id = confirmId;
            string name = confirmName;
            viewMode = ViewMode.List;
            StartAsync("正在删除实例…", () =>
            {
                if (!PanelHost.TryDeleteInstance(id, out string message, out string error))
                    return (false, error);
                return (true, $"已删除实例「{name}」：{message}");
            });
        }

        // ------------------------------------------------------------------ mouse

        private static void HandleMouse(TuiInputEvent ev)
        {
            if (ev.Key != TuiKey.Mouse)
                return;

            int row = ev.MouseY - 1;
            int column = ev.MouseX - 1;

            if (ev.MouseButton == 2)
            {
                if (ev.MousePressed && !ev.MouseMotion)
                    CopyFromScreen(row, column);
                return;
            }

            if (ev.MouseMotion && ev.MouseButton == 0)
            {
                screen.DragSelection(row, column);
                return;
            }

            if (ev.MouseButton == 64 || ev.MouseButton == 65)
            {
                if (viewMode == ViewMode.Logs)
                {
                    int delta = ev.MouseButton == 64 ? 3 : -3;
                    logScroll = Math.Max(0, logScroll + delta);
                }
                else if (viewMode == ViewMode.List)
                {
                    if (ev.MouseButton == 64)
                        selectedIndex = Math.Max(0, selectedIndex - 1);
                    else
                        selectedIndex = Math.Min(Math.Max(0, instances.Count - 1), selectedIndex + 1);
                }
                return;
            }

            if (ev.MouseButton != 0 || !ev.MousePressed)
                return;

            screen.BeginSelection(row, column);

            if (viewMode == ViewMode.List)
            {
                int listTop = 3;
                int listBottom = Math.Max(listTop, screen.Height - 6);
                int visible = Math.Max(1, listBottom - listTop + 1);
                int top = 0;
                if (instances.Count > visible)
                    top = Math.Clamp(selectedIndex - visible / 2, 0, instances.Count - visible);

                if (row >= listTop && row <= listBottom)
                {
                    int index = top + (row - listTop);
                    if (index >= 0 && index < instances.Count)
                        selectedIndex = index;
                }
            }
        }

        private static void CopyFromScreen(int row, int column)
        {
            string text = screen.GetSelectedText();
            if (string.IsNullOrEmpty(text))
                text = screen.GetRowText(row).TrimEnd();

            if (string.IsNullOrEmpty(text))
            {
                statusText = "没有可复制的文本";
                statusFailed = false;
                return;
            }

            if (TuiClipboard.TrySetText(text))
            {
                string preview = text.Replace("\r", "").Replace("\n", " ⏎ ");
                if (preview.Length > 40)
                    preview = preview[..40] + "…";
                statusText = "已复制：" + preview;
                statusFailed = false;
            }
            else
            {
                statusText = "复制失败：无法写入剪贴板";
                statusFailed = true;
            }
        }

        private static void OpenEditorTui()
        {
            PanelInstanceInfo? current = Selected;
            if (current == null)
            {
                statusText = "没有选中的实例";
                statusFailed = true;
                return;
            }

            string root = current.Path;
            if (!TextEditorLauncher.TryResolveFile(root, "config.json", out string relative, out _, out string error))
            {
                statusText = error;
                statusFailed = true;
                return;
            }

            screen.ClearSelection();
            input.Stop();
            screen.Exit();

            string message;
            bool ok;
            try
            {
                ok = TextEditorLauncher.RunTui(
                    root,
                    relative,
                    out message,
                    () => running && !(stopSignal?.IsSet ?? false));
            }
            finally
            {
                if (running && !(stopSignal?.IsSet ?? false))
                {
                    screen.Enter();
                    input.Start();
                    screen.Invalidate();
                }
            }

            statusText = ok ? message : "文本编辑器：" + message;
            statusFailed = !ok;
        }

        private static void OpenPanelWebUi()
        {
            string url = string.IsNullOrWhiteSpace(PanelHost.BrowserPanelUrl)
                ? "http://127.0.0.1:24640/"
                : PanelHost.BrowserPanelUrl;
            if (WebUiLauncher.Open(url, out string error))
            {
                statusText = "已在浏览器打开多实例管理：" + url;
                statusFailed = false;
            }
            else
            {
                statusText = "打开浏览器失败：" + error;
                statusFailed = true;
            }
        }

        // ------------------------------------------------------------------ actions

        private static PanelInstanceInfo? Selected =>
            selectedIndex >= 0 && selectedIndex < instances.Count ? instances[selectedIndex] : null;

        private static void OpenLogs()
        {
            PanelInstanceInfo? current = Selected;
            if (current == null)
                return;
            logId = current.Id;
            logTitle = $"{current.Name}（{current.Id}）";
            logLines = new List<string>();
            logScroll = 0;
            viewMode = ViewMode.Logs;
            RefreshLogs();
        }

        private static void OpenPrompt(ViewMode mode, string title, string label, string initial, string? cloneFrom)
        {
            viewMode = mode;
            promptTitle = title;
            promptLabel = label;
            promptBuffer = initial;
            promptCloneFrom = cloneFrom ?? "";
        }

        private static void OpenClonePrompt()
        {
            PanelInstanceInfo? current = Selected;
            if (current == null)
                return;
            OpenPrompt(ViewMode.PromptClone,
                $"复制实例：{current.Name}（{current.Id}）",
                "新实例名称：",
                current.Name + "-副本",
                current.Id);
        }

        private static void OpenDeleteConfirm()
        {
            PanelInstanceInfo? current = Selected;
            if (current == null)
                return;
            if (current.Running)
            {
                statusText = "实例正在运行，请先停止再删除";
                return;
            }
            confirmId = current.Id;
            confirmName = current.Name;
            viewMode = ViewMode.ConfirmDelete;
        }

        private static void StartSelected()
        {
            PanelInstanceInfo? current = Selected;
            if (current == null)
                return;
            if (current.Running)
            {
                statusText = "实例已在运行";
                return;
            }
            string id = current.Id;
            string name = current.Name;
            StartAsync($"正在启动「{name}」…", () =>
            {
                if (!PanelHost.TryStartInstance(id, out string error))
                    return (false, error);
                return (true, $"已启动「{name}」，正在加载世界…");
            });
        }

        private static void StopSelected()
        {
            PanelInstanceInfo? current = Selected;
            if (current == null)
                return;
            if (!current.Running)
            {
                statusText = "实例未在运行";
                return;
            }
            string id = current.Id;
            string name = current.Name;
            StartAsync($"正在保存并停止「{name}」…", () =>
            {
                if (!PanelHost.TryStopInstance(id, out string message, out string error))
                    return (false, error);
                return (true, $"「{name}」：{message}");
            });
        }

        private static void RestartSelected()
        {
            PanelInstanceInfo? current = Selected;
            if (current == null)
                return;
            string id = current.Id;
            string name = current.Name;
            bool wasRunning = current.Running;
            StartAsync($"正在重启「{name}」…", () =>
            {
                if (wasRunning && !PanelHost.TryStopInstance(id, out _, out string stopError))
                    return (false, stopError);
                if (!PanelHost.TryStartInstance(id, out string startError))
                    return (false, startError);
                return (true, $"已重启「{name}」");
            });
        }

        private static void StartAsync(string label, Func<(bool Ok, string Message)> work)
        {
            if (busy)
            {
                statusText = "上一个操作仍在执行，请稍候…";
                return;
            }
            busy = true;
            busyLabel = label;
            statusText = label;
            statusFailed = false;
            Task.Run(() =>
            {
                try
                {
                    var (ok, message) = work();
                    lock (Sync)
                    {
                        statusText = (ok ? "" : "失败：") + message;
                        statusFailed = !ok;
                    }
                }
                catch (Exception ex)
                {
                    lock (Sync)
                    {
                        statusText = "失败：" + ex.Message;
                        statusFailed = true;
                    }
                }
                finally
                {
                    busy = false;
                    busyLabel = "";
                    PanelInstanceCache.RefreshNow();
                }
            });
        }

        // ------------------------------------------------------------------ rendering

        private static void Render()
        {
            int width = screen.Width;
            int height = screen.Height;
            var rows = new string[height];
            for (int i = 0; i < height; i++)
                rows[i] = "";

            if (viewMode == ViewMode.PromptNew || viewMode == ViewMode.PromptClone)
            {
                RenderPrompt(rows, width, height);
                screen.Render(rows, 3, Math.Min(width - 1, 1 + Style.VisibleWidth(promptLabel) + Style.VisibleWidth(promptBuffer)), true);
                return;
            }
            if (viewMode == ViewMode.ConfirmDelete)
            {
                RenderConfirm(rows, width, height);
                screen.Render(rows, 0, 0, false);
                return;
            }
            if (viewMode == ViewMode.Help)
            {
                RenderHelp(rows, width, height);
                screen.Render(rows, 0, 0, false);
                return;
            }
            if (viewMode == ViewMode.Logs)
            {
                RenderLogs(rows, width, height);
                screen.Render(rows, 0, 0, false);
                return;
            }

            RenderList(rows, width, height);
            screen.Render(rows, 0, 0, false);
        }

        private static string BuildHeader(int width)
        {
            string title = Style.Paint(" ValleyRain 多实例面板 ", Style.Bold, Style.BrightGreen);
            string version = Style.Paint($"v{Banner.Version}", Style.Gray);
            string url = Style.Paint(PanelHost.PanelPrefix.TrimEnd('/'), Style.Cyan);
            int runningCount = instances.Count(inst => inst.Running);
            string counts = Style.Paint($"实例 {instances.Count} · 运行 {runningCount}", Style.Gray);
            string left = $"{title}{version}  {url}  {counts}";
            string right = Style.Paint(DateTime.Now.ToString("HH:mm:ss"), Style.Gray);
            int gap = Math.Max(1, width - Style.VisibleWidth(left) - Style.VisibleWidth(right));
            return left + new string(' ', gap) + right;
        }

        private static string StatusLabel(PanelInstanceInfo inst) => inst.Status switch
        {
            "running" => "运行中",
            "starting" => "启动中",
            _ => "已停止"
        };

        private static string PaintStatus(PanelInstanceInfo inst, string label)
        {
            string color = inst.Status switch
            {
                "running" => Style.Green,
                "starting" => Style.Yellow,
                _ => Style.Gray
            };
            return Style.Paint(label, color);
        }

        private static void RenderList(string[] rows, int width, int height)
        {
            rows[0] = BuildHeader(width);
            rows[1] = Style.Paint(new string('─', width), Style.Gray);

            string header = $"  {"#",-3}{"实例",-30}{"状态",-10}{"游戏端口",-12}{"WebUI",-12}{"在线 / 运行时长"}";
            rows[2] = Style.Paint(TuiText.Truncate(header, width), Style.Gray);

            int listTop = 3;
            int listBottom = Math.Max(listTop, height - 6);
            int visible = Math.Max(1, listBottom - listTop + 1);
            int top = 0;

            if (instances.Count == 0)
            {
                rows[listTop] = Style.Paint("  还没有实例，按 n 新建，或按 c 从现有实例复制（暂无）", Style.Gray);
            }
            else
            {
                if (instances.Count > visible)
                    top = Math.Clamp(selectedIndex - visible / 2, 0, instances.Count - visible);

                for (int i = 0; i < visible && top + i < instances.Count; i++)
                {
                    int index = top + i;
                    PanelInstanceInfo inst = instances[index];
                    bool selected = index == selectedIndex;
                    string marker = selected ? Style.Paint("▶ ", Style.Bold, Style.BrightGreen) : "  ";
                    string status = StatusLabel(inst);
                    string info = "";
                    if (inst.Running)
                    {
                        info = inst.PlayersOnline.HasValue ? $"{inst.PlayersOnline.Value} 人" : "—";
                        if (inst.UptimeSeconds.HasValue && inst.UptimeSeconds.Value > 0)
                            info += $" · {FormatUptime(inst.UptimeSeconds.Value)}";
                    }

                    string nameCell = Style.PadVisible(TuiText.Truncate($"{inst.Name} ({inst.Id})", 28), 30);
                    if (selected)
                        nameCell = Style.Paint(nameCell, Style.Bold, Style.BrightWhite);

                    string row = marker + nameCell +
                                 Style.PadVisible(PaintStatus(inst, status), 10) +
                                 Style.PadVisible($"UDP {inst.GamePort}", 12) +
                                 Style.PadVisible($"WEB {inst.RemotePort}", 12) +
                                 Style.Paint(info, Style.Gray);
                    rows[listTop + i] = TuiText.Truncate(row, width);
                }

                if (instances.Count > visible)
                {
                    string pos = $" {top + 1}-{Math.Min(top + visible, instances.Count)}/{instances.Count} ";
                    string baseHeader = $"  实例列表（{instances.Count}）";
                    int gap = Math.Max(1, width - Style.VisibleWidth(baseHeader) - Style.VisibleWidth(pos));
                    rows[2] = Style.Paint(TuiText.Truncate(baseHeader + new string(' ', gap) + pos, width), Style.Gray);
                }
            }

            rows[height - 5] = Style.Paint(new string('─', width), Style.Gray);
            PanelInstanceInfo? current = Selected;
            if (current != null)
            {
                string status = StatusLabel(current);
                string pidText = current.Pid > 0 ? current.Pid.ToString() : "—";
                string players = current.Running && current.PlayersOnline.HasValue
                    ? $"{current.PlayersOnline.Value} 人"
                    : "—";
                string uptime = current.Running && current.UptimeSeconds.HasValue
                    ? FormatUptime(current.UptimeSeconds.Value)
                    : "—";
                rows[height - 4] = TuiText.Truncate(
                    $" 实例：{current.Name}（{current.Id}） · 状态：{status} · PID：{pidText} · 在线：{players} · 运行：{uptime}",
                    width);

                string webUrl = current.RemoteEnabled
                    ? $"{PanelHost.PanelPrefix.TrimEnd('/')}/i/{current.Id}/"
                    : "WebUI 未启用";
                rows[height - 3] = Style.Paint(TuiText.Truncate(
                    $" 目录：{current.Path} · WebUI：{webUrl}",
                    width), Style.Gray);
            }
            else
            {
                rows[height - 4] = "";
                rows[height - 3] = "";
            }

            string hints = " ↑↓ 选择 · Enter 启动/日志 · s/x/r 启停重启 · e 编辑配置 · l 日志 · n 新建 · c 复制 · d 删除 · F7 WebUI · ? 帮助";
            rows[height - 2] = Style.Paint(TuiText.Truncate(hints, width), Style.Gray);

            string footer;
            if (busy)
            {
                string[] spinner = { "⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏" };
                string frame = spinner[(int)(Environment.TickCount64 / 100 % spinner.Length)];
                footer = Style.Paint($" {frame} {busyLabel}", Style.Yellow);
            }
            else
            {
                footer = Style.Paint(" " + statusText, statusFailed ? Style.Red : Style.Gray);
            }
            rows[height - 1] = TuiText.Truncate(footer, width);
        }

        private static void RenderHelp(string[] rows, int width, int height)
        {
            rows[0] = BuildHeader(width);
            rows[1] = Style.Paint(new string('─', width), Style.Gray);
            rows[2] = Style.Paint(" 快捷键帮助", Style.Bold, Style.BrightWhite);

            (string Key, string Desc)[] help =
            {
                ("↑ / ↓ / k / j", "选择实例；Home / End / PgUp / PgDn 快速跳转"),
                ("Enter", "实例已停止时启动；运行中时打开日志"),
                ("s / x / r", "启动 / 停止（优先优雅保存退出）/ 重启选中实例"),
                ("e", "用内置 Textm 精简版（终端 TUI）编辑选中实例的 config.json"),
                ("l", "查看选中实例的最新日志（↑↓ / PgUp / PgDn 滚动，r 刷新）"),
                ("n", "新建空白实例（自动分配游戏端口与 WebUI 端口）"),
                ("c", "复制选中实例（配置、mod、插件、存档与备份；源实例需已停止）"),
                ("d", "删除选中实例（移入 instances/.trash，需先停止）"),
                ("F5", "立即刷新实例状态"),
                ("F7", "用默认浏览器打开 WebUI（默认进入多实例管理页面）"),
                ("鼠标", "左键拖选文字 · 右键复制选区（无选区时复制所在行）"),
                ("Ctrl+L", "重绘终端画面"),
                ("?", "打开 / 关闭本帮助"),
                ("q / Ctrl+C", "退出面板（已启动的实例会继续在后台运行）")
            };

            int row = 4;
            foreach (var item in help)
            {
                if (row >= height - 2)
                    break;
                rows[row++] = $" {Style.Paint(item.Key.PadRight(16), Style.Cyan)} {item.Desc}";
            }

            rows[height - 2] = Style.Paint(" Esc / q / ? 返回实例列表", Style.Gray);
            rows[height - 1] = Style.Paint(" " + statusText, statusFailed ? Style.Red : Style.Gray);
        }

        private static void RenderConfirm(string[] rows, int width, int height)
        {
            rows[0] = BuildHeader(width);
            rows[1] = Style.Paint(new string('─', width), Style.Gray);
            rows[2] = Style.Paint(" 删除实例确认", Style.Bold, Style.BrightRed);
            rows[4] = $" 确定删除实例「{confirmName}」（{confirmId}）吗？实例目录会移入 instances/.trash。";
            rows[6] = Style.Paint(" y / Enter 确认删除 · n / Esc 取消", Style.Gray);
            rows[height - 1] = Style.Paint(" " + statusText, Style.Gray);
        }

        private static void RenderPrompt(string[] rows, int width, int height)
        {
            rows[0] = BuildHeader(width);
            rows[1] = Style.Paint(new string('─', width), Style.Gray);
            rows[2] = Style.Paint(" " + promptTitle, Style.Bold, Style.BrightWhite);
            string value = promptLabel + promptBuffer;
            rows[3] = " " + value;
            rows[5] = Style.Paint(" Enter 确认 · Esc 取消 · Backspace 删除", Style.Gray);
            if (viewMode == ViewMode.PromptClone && !string.IsNullOrWhiteSpace(promptCloneFrom))
                rows[4] = Style.Paint($" 将从实例 {promptCloneFrom} 复制配置、mod、插件、存档与备份（源实例需已停止）", Style.Gray);
            rows[height - 1] = Style.Paint(" " + statusText, Style.Gray);
        }

        private static void RenderLogs(string[] rows, int width, int height)
        {
            rows[0] = BuildHeader(width);
            rows[1] = Style.Paint(new string('─', width), Style.Gray);
            int top = 3;
            int bottom = Math.Max(top, height - 3);
            int visible = bottom - top + 1;
            int maxScroll = Math.Max(0, logLines.Count - visible);
            logScroll = Math.Clamp(logScroll, 0, maxScroll);
            int firstLine = logLines.Count == 0 ? 0 : maxScroll - logScroll + 1;
            int lastLine = Math.Min(logLines.Count, maxScroll - logScroll + visible);
            rows[2] = Style.Paint($" 日志：{logTitle} · 第 {firstLine}-{lastLine} / {logLines.Count} 行", Style.Bold, Style.BrightWhite);

            for (int i = 0; i < visible; i++)
            {
                int index = maxScroll - logScroll + i;
                if (index >= 0 && index < logLines.Count)
                {
                    string line = logLines[index];
                    string color = line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                                   line.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
                        ? Style.BrightRed
                        : line.Contains("WARN", StringComparison.OrdinalIgnoreCase)
                            ? Style.Yellow
                            : "";
                    string fitted = TuiText.Fit(TuiText.Truncate(line, width), width);
                    rows[top + i] = string.IsNullOrEmpty(color) ? fitted : Style.Paint(fitted, color);
                }
            }

            rows[height - 2] = Style.Paint(" ↑↓ / PgUp PgDn 滚动 · r 刷新 · F7 WebUI · 左键拖选/右键复制 · Esc / q 返回列表", Style.Gray);
            rows[height - 1] = Style.Paint(" " + (busy ? busyLabel : statusText), statusFailed ? Style.Red : Style.Gray);
        }

        private static string FormatUptime(long seconds)
        {
            if (seconds < 60) return $"{seconds}秒";
            if (seconds < 3600) return $"{seconds / 60}分";
            return $"{seconds / 3600}时{(seconds % 3600) / 60}分";
        }
    }
}
