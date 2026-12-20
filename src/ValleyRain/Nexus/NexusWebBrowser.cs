#pragma warning disable CA1416
#pragma warning disable SYSLIB0050

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace ValleyRain
{
    /// <summary>User-facing failure from the built-in Nexus browser automation.</summary>
    internal sealed class NexusBrowserException : Exception
    {
        public NexusBrowserException(string message) : base(message)
        {
        }

        public NexusBrowserException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    /// <summary>
    /// Built-in WebView2 window used for Nexus manual downloads (ported from FireSVM's
    /// <c>WebViewOperator</c>). It navigates to the Nexus file page, clicks “Manual/Slow download”
    /// inside the page, captures the signed CDN link and hands it to <see cref="HttpDownloader"/>.
    /// The WebView2 profile lives under <c>data/nexus-browser</c> so the login survives restarts.
    /// </summary>
    internal sealed class NexusWebBrowser
    {
        internal static NexusWebBrowser Instance { get; } = new();

        private const string WindowClassName = "ValleyRainNexusBrowserWindow";
        private const string WindowTitle = "谷雨端 - Nexus 浏览器";
        private const uint WM_SIZE = 0x0005;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_APP_INIT = 0x8001;
        private const uint WM_APP_TASK = 0x8002;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNORMAL = 1;
        private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;

        private const string ScriptManualHrefs = """
            (() => {
                const links = [];
                const collect = (root) => {
                    if (!root || !root.querySelectorAll) {
                        return;
                    }
                    root.querySelectorAll('a').forEach((anchor) => {
                        const text = (anchor.innerText || anchor.textContent || '').trim();
                        if (/^Start download manually$/i.test(text)) {
                            links.push(anchor.href || anchor.getAttribute('href') || '');
                        }
                    });
                };
                collect(document);
                document.querySelectorAll('*').forEach((element) => collect(element.shadowRoot));
                return links;
            })()
            """;

        private const string ScriptRetryableErrorText = """
            (() => {
                const texts = [];
                const addText = (value) => {
                    if (value) {
                        texts.push(String(value));
                    }
                };
                const collectText = (root) => {
                    if (!root) {
                        return;
                    }
                    addText(root.innerText || root.textContent || '');
                    if (root.querySelectorAll) {
                        root.querySelectorAll('template[shadowrootmode], template[shadowroot], template').forEach((template) => {
                            addText(template.content ? template.content.textContent : template.textContent);
                            addText(template.innerHTML);
                        });
                    }
                };
                collectText(document.body);
                document.querySelectorAll('mod-file-download').forEach((downloadComponent) => {
                    collectText(downloadComponent.shadowRoot);
                    collectText(downloadComponent);
                    addText(downloadComponent.outerHTML);
                });
                return texts.join('\n');
            })()
            """;

        private const string ScriptDonationVisible = """
            (() => {
                const el = document.querySelector('.donation-wrapper');
                if (!el) return false;
                const style = window.getComputedStyle(el);
                if (!style || style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') return false;
                const rect = el.getBoundingClientRect();
                return rect.width > 0 && rect.height > 0;
            })()
            """;

        private const string ScriptSlowButtonExists =
            "document.querySelector('mod-file-download')?.shadowRoot?.querySelector('button') !== null;";

        private const string ScriptClickSlowButton = """
            (() => {
                const button = document.querySelector('mod-file-download')?.shadowRoot?.querySelector('button');
                if (!button) return false;
                button.click();
                return true;
            })()
            """;

        private const string ScriptGenerateDownloadUrl = """
            (function() {
                var game_id = window.current_game_id;
                var file_id = window.location.href.match(/file_id=(\d+)/);
                if (!game_id) throw new Error('game_id not found');
                if (!file_id) throw new Error('file_id not found');
                file_id = file_id[1];

                var request = new XMLHttpRequest();
                request.open('POST', '/Core/Libs/Common/Managers/Downloads?GenerateDownloadUrl', false);
                request.setRequestHeader('Content-Type', 'application/x-www-form-urlencoded');
                request.send('fid=' + encodeURIComponent(file_id) + '&game_id=' + encodeURIComponent(game_id));

                if (request.status === 200) {
                    var data = JSON.parse(request.responseText);
                    if (data && data.url) {
                        return data.url;
                    }
                    return null;
                }
                return null;
            })()
            """;

        private readonly object _queueGate = new();
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly TaskCompletionSource<bool> _initTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _started;
        private Thread? _thread;
        private IntPtr _hwnd;
        private string _userDataFolder = "";
        private CoreWebView2Controller? _controller;
        private CoreWebView2? _core;
        private UiSyncContext? _uiContext;
        private string? _initError;
        private WndProcDelegate? _wndProcDelegate;
        private int _captureActive;
        private string? _capturedUri;
        private int _windowVisible;

        private static readonly Lazy<(bool Available, string Version, string? FixedFolder)> RuntimeInfo = new(() =>
        {
            string fixedFolder = Path.Combine(InstanceContext.SharedRoot, "webview2");
            string fixedExe = Path.Combine(fixedFolder, "msedgewebview2.exe");
            if (File.Exists(fixedExe))
            {
                string version = "fixed";
                try
                {
                    version = System.Diagnostics.FileVersionInfo.GetVersionInfo(fixedExe).FileVersion ?? "fixed";
                }
                catch
                {
                    // Keep the generic label if the version resource is unavailable.
                }
                return (true, version + " (内置)", fixedFolder);
            }

            try
            {
                string found = CoreWebView2Environment.GetAvailableBrowserVersionString();
                return (!string.IsNullOrWhiteSpace(found), found ?? "", null);
            }
            catch
            {
                return (false, "", null);
            }
        });

        private NexusWebBrowser()
        {
        }

        internal static bool IsRuntimeAvailable(out string version)
        {
            (bool available, string found, _) = RuntimeInfo.Value;
            version = found;
            return available;
        }

        internal bool IsWindowOpen => Volatile.Read(ref _windowVisible) != 0;

        internal bool IsBusyResolving => Volatile.Read(ref _captureActive) != 0;

        // ------------------------------------------------------------------ public entry points

        /// <summary>Opens (or re-shows) the built-in browser for a one-time Nexus login.</summary>
        internal Task<string> OpenLoginWindowAsync(string? modId, Action<string>? report)
        {
            return InvokeBrowserAsync(async () =>
            {
                string currentUrl = "";
                try
                {
                    currentUrl = _core?.Source ?? "";
                }
                catch
                {
                    // Source can throw while the browser is closing.
                }

                bool wasOpen = IsWindowOpen;
                ShowWindowCore();
                if (wasOpen && currentUrl.Contains("nexusmods.com", StringComparison.OrdinalIgnoreCase))
                {
                    report?.Invoke("Nexus 浏览器窗口已在桌面上，请直接登录或在窗口内操作");
                    await Task.Delay(150);
                    return currentUrl;
                }

                string url = string.IsNullOrWhiteSpace(modId)
                    ? "https://www.nexusmods.com/stardewvalley"
                    : $"https://www.nexusmods.com/stardewvalley/mods/{Uri.EscapeDataString(modId.Trim())}?tab=files";
                report?.Invoke("已打开 Nexus 浏览器窗口，请在窗口中登录 N 网（登录状态会保留）");
                _core!.Navigate(url);
                await Task.Delay(250);
                return url;
            });
        }

        internal void CloseWindow()
        {
            Enqueue(HideWindowCore);
        }

        /// <summary>
        /// Resolves a signed Nexus download link for one file by simulating clicks on the file page.
        /// Blocking wrapper for the synchronous mod-market worker.
        /// </summary>
        internal string ResolveManualDownloadUrl(string modId, string fileId, Action<string>? report)
        {
            Task<string> task = InvokeBrowserAsync(async () =>
            {
                BeginCapture();
                try
                {
                    string url = await ResolveCoreAsync(modId, fileId, report);
                    HideWindowCore();
                    return url;
                }
                finally
                {
                    EndCapture();
                }
            });

            try
            {
                return task.Wait(TimeSpan.FromMinutes(8))
                    ? task.Result
                    : throw new NexusBrowserException("Nexus 内置浏览器操作超时。");
            }
            catch (AggregateException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
        }

        // ------------------------------------------------------------------ UI thread / WebView2 host

        private CoreWebView2 EnsureCore()
        {
            if (Interlocked.CompareExchange(ref _started, 1, 0) == 0)
            {
                StartUiThread();
            }

            if (!_initTcs.Task.Wait(TimeSpan.FromSeconds(45)))
                throw new NexusBrowserException("Nexus 内置浏览器启动超时。");

            if (_initTcs.Task.IsFaulted)
            {
                Exception? error = _initTcs.Task.Exception?.GetBaseException();
                if (error is NexusBrowserException browserError)
                    throw browserError;
                throw new NexusBrowserException(_initError ?? error?.Message ?? "Nexus 内置浏览器启动失败。");
            }

            return _core ?? throw new NexusBrowserException(_initError ?? "Nexus 内置浏览器尚未就绪。");
        }

        private void StartUiThread()
        {
            _userDataFolder = InstanceContext.Resolve(Path.Combine("data", "nexus-browser"));
            _thread = new Thread(ThreadMain)
            {
                IsBackground = true,
                Name = "ValleyRain-NexusWebView"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        private void ThreadMain()
        {
            try
            {
                Directory.CreateDirectory(_userDataFolder);
                IntPtr module = GetModuleHandleW(null);
                RegisterWindowClass(module);
                _hwnd = CreateWindowExW(
                    0,
                    WindowClassName,
                    WindowTitle,
                    WS_OVERLAPPEDWINDOW,
                    unchecked((int)0x80000000),
                    unchecked((int)0x80000000),
                    1120,
                    840,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    module,
                    IntPtr.Zero);
                if (_hwnd == IntPtr.Zero)
                    throw new InvalidOperationException($"创建浏览器窗口失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");

                _uiContext = new UiSyncContext(this);
                SynchronizationContext.SetSynchronizationContext(_uiContext);
                PostMessageW(_hwnd, WM_APP_INIT, IntPtr.Zero, IntPtr.Zero);

                while (GetMessageW(out MSG message, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref message);
                    DispatchMessageW(ref message);
                }
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
                _initTcs.TrySetException(new NexusBrowserException(
                    "无法初始化 Nexus 内置浏览器（需要 Microsoft Edge WebView2 Runtime）：" + ex.Message, ex));
            }
            finally
            {
                _initTcs.TrySetException(new NexusBrowserException(_initError ?? "Nexus 内置浏览器已关闭。"));
            }
        }

        private async Task InitializeWebViewAsync()
        {
            try
            {
                string? fixedRuntime = RuntimeInfo.Value.FixedFolder;
                CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(fixedRuntime, _userDataFolder, null);
                CoreWebView2Controller controller = await environment.CreateCoreWebView2ControllerAsync(_hwnd);
                _controller = controller;
                GetClientRect(_hwnd, out RECT rect);
                controller.Bounds = new Rectangle(0, 0, Math.Max(1, rect.Right - rect.Left), Math.Max(1, rect.Bottom - rect.Top));

                CoreWebView2 core = controller.CoreWebView2;
                _core = core;
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += OnWebResourceRequested;
                core.DownloadStarting += OnDownloadStarting;
                core.NewWindowRequested += OnNewWindowRequested;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDevToolsEnabled = true;
                _initTcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                _initError = ex.Message;
                _initTcs.TrySetException(new NexusBrowserException(
                    "无法初始化 Nexus 内置浏览器（需要 Microsoft Edge WebView2 Runtime，可从 https://developer.microsoft.com/microsoft-edge/webview2/ 安装）：" + ex.Message, ex));
            }
        }

        private void RegisterWindowClass(IntPtr module)
        {
            _wndProcDelegate = WndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                hInstance = module,
                lpszClassName = WindowClassName
            };
            if (RegisterClassExW(ref wc) == 0 && Marshal.GetLastWin32Error() != 1400) // ERROR_CLASS_ALREADY_EXISTS
                throw new InvalidOperationException($"注册浏览器窗口类失败（Win32 错误 {Marshal.GetLastWin32Error()}）。");
        }

        private IntPtr WndProc(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            switch (message)
            {
                case WM_SIZE:
                    if (_controller != null)
                    {
                        int width = (int)(lParam.ToInt64() & 0xFFFF);
                        int height = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                        if (width > 0 && height > 0)
                            _controller.Bounds = new Rectangle(0, 0, width, height);
                    }
                    return IntPtr.Zero;

                case WM_CLOSE:
                    HideWindowCore();
                    return IntPtr.Zero;

                case WM_APP_INIT:
                    _ = InitializeWebViewAsync();
                    return IntPtr.Zero;

                case WM_APP_TASK:
                    DrainQueue();
                    return IntPtr.Zero;

                case WM_DESTROY:
                    PostQuitMessage(0);
                    return IntPtr.Zero;

                default:
                    return DefWindowProcW(hWnd, message, wParam, lParam);
            }
        }

        private void DrainQueue()
        {
            while (_queue.TryDequeue(out Action? action))
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Log.Warn("ModMarket", "Nexus 浏览器后台任务异常：" + ex.Message);
                }
            }
        }

        private void Enqueue(Action action)
        {
            lock (_queueGate)
                _queue.Enqueue(action);

            IntPtr hwnd = _hwnd;
            if (hwnd != IntPtr.Zero)
                PostMessageW(hwnd, WM_APP_TASK, IntPtr.Zero, IntPtr.Zero);
        }

        private async Task<T> InvokeBrowserAsync<T>(Func<Task<T>> action)
        {
            CoreWebView2 core = EnsureCore();
            if (core == null)
                throw new NexusBrowserException("Nexus 内置浏览器尚未就绪。");

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(async () =>
            {
                try
                {
                    T result = await action();
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            return await tcs.Task.ConfigureAwait(false);
        }

        private void ShowWindowCore()
        {
            if (_hwnd == IntPtr.Zero)
                return;
            ShowWindow(_hwnd, SW_SHOWNORMAL);
            SetForegroundWindow(_hwnd);
            SetWindowTextW(_hwnd, WindowTitle);
            Volatile.Write(ref _windowVisible, 1);
        }

        private void HideWindowCore()
        {
            if (_hwnd == IntPtr.Zero)
                return;
            ShowWindow(_hwnd, SW_HIDE);
            Volatile.Write(ref _windowVisible, 0);
        }

        private sealed class UiSyncContext : SynchronizationContext
        {
            private readonly NexusWebBrowser _owner;

            public UiSyncContext(NexusWebBrowser owner)
            {
                _owner = owner;
            }

            public override void Post(SendOrPostCallback d, object? state)
            {
                _owner.Enqueue(() => d(state));
            }

            public override void Send(SendOrPostCallback d, object? state)
            {
                if (Environment.CurrentManagedThreadId == _owner._thread?.ManagedThreadId)
                {
                    d(state);
                    return;
                }

                using var signal = new ManualResetEventSlim(false);
                Exception? error = null;
                _owner.Enqueue(() =>
                {
                    try
                    {
                        d(state);
                    }
                    catch (Exception ex)
                    {
                        error = ex;
                    }
                    finally
                    {
                        signal.Set();
                    }
                });
                if (!signal.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("Nexus 浏览器 UI 线程未响应。");
                if (error != null)
                    throw error;
            }

            public override SynchronizationContext CreateCopy() => this;
        }

        // ------------------------------------------------------------------ WebView2 events

        private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
        {
            if (Volatile.Read(ref _captureActive) == 0)
                return;

            string uri = args.Request.Uri;
            if (!NexusManualDownloadLink.IsCompressedDownloadUrl(uri))
                return;

            CoreWebView2? core = sender as CoreWebView2 ?? _core;
            if (core == null)
                return;
            try
            {
                args.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(Array.Empty<byte>()), 204, "No Content", "");
                Volatile.Write(ref _capturedUri, uri);
            }
            catch (Exception ex)
            {
                Log.Warn("ModMarket", "拦截 Nexus 下载请求失败：" + ex.Message);
            }
        }

        private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args)
        {
            if (Volatile.Read(ref _captureActive) == 0)
                return;

            string? uri = args.DownloadOperation?.Uri;
            if (!NexusManualDownloadLink.ShouldCaptureBuiltInDownload(uri, args.ResultFilePath))
                return;

            args.Cancel = true;
            args.Handled = true;
            Volatile.Write(ref _capturedUri, uri);
            Log.Info("ModMarket", "已取消 WebView 内置下载，改用下载器处理：" + uri);
        }

        private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            if (string.IsNullOrWhiteSpace(args.Uri))
                return;
            args.Handled = true;
            string uri = args.Uri;
            Enqueue(() =>
            {
                try
                {
                    _core?.Navigate(uri);
                }
                catch
                {
                    // Pop-up redirects are best effort; the original page stays usable.
                }
            });
        }

        // ------------------------------------------------------------------ automation (ported from WebViewOperator)

        private void BeginCapture()
        {
            Volatile.Write(ref _capturedUri, null);
            Interlocked.Exchange(ref _captureActive, 1);
        }

        private void EndCapture()
        {
            Interlocked.Exchange(ref _captureActive, 0);
        }

        private string? TakeCapturedUri() => Interlocked.Exchange(ref _capturedUri, null);

        private async Task<string> ResolveCoreAsync(string modId, string fileId, Action<string>? report)
        {
            string pageUrl = $"https://www.nexusmods.com/stardewvalley/mods/{Uri.EscapeDataString(modId)}?tab=files&file_id={Uri.EscapeDataString(fileId)}";
            ShowWindowCore();
            Volatile.Write(ref _capturedUri, null);
            report?.Invoke("打开 Nexus 文件页");
            _core!.Navigate(pageUrl);
            await EnsureLoggedInAsync(report);

            int reloadRetryCount = 0;
            while (true)
            {
                try
                {
                    string? direct = await TryBeginDownloadOrFallbackAsync(report);
                    if (!string.IsNullOrWhiteSpace(direct))
                        return direct!;

                    report?.Invoke("等待 Nexus 生成下载链接");
                    return await WaitForDownloadUriAsync(report);
                }
                catch (NexusRetryableException)
                {
                    if (reloadRetryCount >= 3)
                    {
                        throw new NexusBrowserException(
                            "N 网下载页连续出现 “Something went wrong.” 错误，已自动刷新重试 3 次仍然失败。");
                    }
                    reloadRetryCount++;
                    report?.Invoke($"N 网下载页返回可重试错误，正在刷新重试（{reloadRetryCount}/3）");
                    Volatile.Write(ref _capturedUri, null);
                    _core.Reload();
                    await Task.Delay(500);
                    await EnsureLoggedInAsync(report);
                }
            }
        }

        private async Task EnsureLoggedInAsync(Action<string>? report)
        {
            ShowWindowCore();
            long started = Environment.TickCount64;
            bool loginAnnounced = false;
            while (true)
            {
                bool? state = await ProbeLoginStateAsync();
                if (state == false)
                {
                    if (loginAnnounced)
                        report?.Invoke("Nexus 已登录，继续下载");
                    return;
                }

                long elapsed = (Environment.TickCount64 - started) / 1000;
                if (state == true)
                {
                    if (!loginAnnounced)
                    {
                        loginAnnounced = true;
                        report?.Invoke("检测到未登录：请在弹出的 Nexus 浏览器窗口登录（登录后自动继续，最多等待 5 分钟）");
                    }
                    if (elapsed > 300)
                        throw new NexusBrowserException("等待 Nexus 登录超时：请先点「打开 Nexus 登录窗口」完成登录后再试。");
                }
                else if (elapsed > 60)
                {
                    string? title = await GetPageTitleAsync();
                    throw new NexusBrowserException(
                        $"Nexus 页面似乎没有成功加载（当前页面：{title}）。如有 Cloudflare 验证，请在 Nexus 浏览器窗口完成后重试。");
                }

                await Task.Delay(1000);
            }
        }

        private async Task<bool?> ProbeLoginStateAsync()
        {
            if (await ExecuteBoolAsync("document.getElementById('login') !== null;") == true)
                return true;
            if (await ExecuteBoolAsync("document.querySelector('div.nav-interact-buttons') !== null;") == true)
                return false;
            if (await SlowDownloadButtonExistsAsync())
                return false;
            if (await ExecuteBoolAsync("document.querySelector('a[href*=\"/users/\"], a[href*=\"/my-account\"], [data-e2eid=\"user-menu\"]') !== null;") == true)
                return false;
            return null;
        }

        private async Task<string?> GetPageTitleAsync()
        {
            string? title = DecodeScriptString(await ExecuteScriptSafeAsync("document.title || location.href || ''"));
            return string.IsNullOrWhiteSpace(title) ? "未知页面" : title;
        }

        private async Task<string?> TryBeginDownloadOrFallbackAsync(Action<string>? report)
        {
            try
            {
                await ClickDownloadButtonAsync(report);
                return null;
            }
            catch (NexusRetryableException)
            {
                throw;
            }
            catch (NexusBrowserException ex)
            {
                report?.Invoke("无法点击下载按钮，改用页面接口获取下载链接");
                Log.Debug("ModMarket", "Nexus 点击下载按钮失败，尝试方案二：" + ex.Message);
                string url = await SendGenerateDownloadUrlAsync();
                report?.Invoke("已通过页面接口获取链接，等待 5 秒");
                await Task.Delay(5000);
                return url;
            }
        }

        private async Task ClickDownloadButtonAsync(Action<string>? report)
        {
            report?.Invoke("定位 Nexus 下载按钮");
            bool newVersion = await WaitForDownloadButtonKindAsync();
            if (newVersion)
            {
                await WaitDonationVisibleAsync(async () =>
                {
                    await ExecuteScriptSafeAsync(ScriptClickSlowButton);
                    await Task.Delay(500);
                });
                return;
            }

            string? buttonId = await FindOldDownloadButtonAsync();
            if (buttonId == null)
                throw new NexusBrowserException("未找到 Nexus 下载按钮。");
            await WaitDonationVisibleAsync(async () =>
            {
                await ExecuteScriptSafeAsync($"document.getElementById('{buttonId}')?.click();");
                await Task.Delay(500);
            });
        }

        private async Task<bool> WaitForDownloadButtonKindAsync()
        {
            for (int i = 0; i < 60; i++)
            {
                if (await ExistsByIdAsync("slowDownloadButton") || await ExistsByIdAsync("startDownloadButton"))
                    return false;
                if (await SlowDownloadButtonExistsAsync())
                    return true;
                if (await IsRetryableDownloadErrorShownAsync())
                    throw new NexusRetryableException();
                await Task.Delay(1000);
            }
            throw new NexusBrowserException("未找到 Nexus 下载按钮（文件页可能未加载完成或被限制）。");
        }

        private async Task<string?> FindOldDownloadButtonAsync()
        {
            for (int i = 0; i < 60; i++)
            {
                if (await ExistsByIdAsync("slowDownloadButton"))
                    return "slowDownloadButton";
                if (await ExistsByIdAsync("startDownloadButton"))
                    return "startDownloadButton";
                await Task.Delay(1000);
            }
            return null;
        }

        private async Task WaitDonationVisibleAsync(Func<Task> clickAction)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (await ExecuteBoolAsync(ScriptDonationVisible) == true)
                    return;
                await clickAction();
            }
            if (await ExecuteBoolAsync(ScriptDonationVisible) == true)
                return;
            throw new NexusBrowserException("点击 Nexus 下载按钮 20 次仍未进入下载步骤。");
        }

        private async Task<string> WaitForDownloadUriAsync(Action<string>? report)
        {
            for (int i = 0; i <= 30; i++)
            {
                await Task.Delay(1000);
                string? captured = TakeCapturedUri();
                if (!string.IsNullOrWhiteSpace(captured))
                    return captured!;

                string? manual = await TryGetManualDownloadUriAsync();
                if (!string.IsNullOrWhiteSpace(manual))
                    return manual!;

                if (await IsRetryableDownloadErrorShownAsync())
                    throw new NexusRetryableException();

                if (i > 0 && i % 5 == 0)
                    report?.Invoke($"等待 Nexus 生成下载链接…（{i} 秒）");
            }
            throw new NexusBrowserException("Nexus 下载长时间未开始（30 秒超时）。");
        }

        private async Task<string?> TryGetManualDownloadUriAsync()
        {
            string? raw = await ExecuteScriptSafeAsync(ScriptManualHrefs);
            if (string.IsNullOrWhiteSpace(raw) || raw == "null")
                return null;
            try
            {
                List<string> links = JsonSerializer.Deserialize<List<string>>(raw) ?? new List<string>();
                return links.FirstOrDefault(NexusManualDownloadLink.LooksLikeSignedDownloadUrl);
            }
            catch
            {
                return null;
            }
        }

        private async Task<bool> IsRetryableDownloadErrorShownAsync()
        {
            string? raw = await ExecuteScriptSafeAsync(ScriptRetryableErrorText);
            string? text = DecodeScriptString(raw);
            return NexusManualDownloadLink.IsRetryableDownloadError(text);
        }

        private async Task<string> SendGenerateDownloadUrlAsync()
        {
            try
            {
                string? raw = await ExecuteScriptSafeAsync(ScriptGenerateDownloadUrl);
                string? url = DecodeScriptString(raw);
                if (!string.IsNullOrWhiteSpace(url) && url.Contains("http", StringComparison.OrdinalIgnoreCase))
                    return url!;
            }
            catch (Exception ex)
            {
                throw new NexusBrowserException("通过 Nexus 页面接口获取下载链接失败：" + ex.Message, ex);
            }
            throw new NexusBrowserException("通过 Nexus 页面接口没有获取到下载链接。");
        }

        private async Task<bool> SlowDownloadButtonExistsAsync() =>
            await ExecuteBoolAsync(ScriptSlowButtonExists) == true;

        private async Task<bool> ExistsByIdAsync(string id) =>
            await ExecuteBoolAsync($"document.getElementById('{id}') !== null;") == true;

        private async Task<bool?> ExecuteBoolAsync(string script)
        {
            string? raw = await ExecuteScriptSafeAsync(script);
            if (raw == "true")
                return true;
            if (raw == "false")
                return false;
            return null;
        }

        private async Task<string?> ExecuteScriptSafeAsync(string script)
        {
            try
            {
                return await _core!.ExecuteScriptAsync(script);
            }
            catch (Exception ex)
            {
                Log.Debug("ModMarket", "Nexus 页面脚本执行失败：" + ex.Message);
                return null;
            }
        }

        private static string? DecodeScriptString(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw == "null")
                return null;
            try
            {
                return JsonSerializer.Deserialize<string>(raw) ?? raw.Trim('"');
            }
            catch
            {
                return raw.Trim('"');
            }
        }

        private sealed class NexusRetryableException : Exception
        {
        }

        // ------------------------------------------------------------------ Win32 interop

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            IntPtr hWndParent,
            IntPtr hMenu,
            IntPtr hInstance,
            IntPtr lpParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SetWindowTextW(IntPtr hWnd, string lpString);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandleW(string? lpModuleName);
    }
}
