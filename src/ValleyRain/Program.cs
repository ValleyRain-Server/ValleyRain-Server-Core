#pragma warning disable SYSLIB0050

using System;
using System.Diagnostics;
using System.Threading;
using ValleyRain.Cli.Tui;
using ValleyRain.Smapi;
using Lidgren.Network;
using StardewValley;

namespace ValleyRain
{
    partial class Program
    {
        static int Main(string[] args)
        {
            // Helper mode: wait for the old server to exit, then relaunch it.
            if (Relauncher.IsHelper(args))
                return Relauncher.RunHelper(args);

            // EULA gate: the program still opens, but the server/panel only starts after the
            // operator accepts the complete EULA.txt. Interactive sessions get a prompt page.
            if (!IsInfoOnlyArgs(args))
            {
                if (!Eula.EnsureAccepted(out string eulaMessage))
                {
                    if (!Eula.CanPromptInteractively(args))
                    {
                        Console.Error.WriteLine(eulaMessage);
                        return 1;
                    }

                    if (!Eula.WaitForAcceptance())
                        return 0;
                }
            }

            // Supervisor mode: launch the server as a child process and restart it on crashes.
            if (Watchdog.IsRequested(args))
                return Watchdog.Run(args);

            // Standalone control panel: manage instances without loading the game runtime.
            if (PanelHost.IsRequested(args))
                return PanelHost.Run(args);

            try
            {
                InstanceStore.SelectForServer(args);
            }
            catch (StartupException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }

            InstanceStore.WriteRunPid();
            try
            {
                return RunServer(args);
            }
            finally
            {
                InstanceStore.RemoveRunPid();
            }
        }

        private static bool IsInfoOnlyArgs(string[] args)
        {
            foreach (string arg in args)
            {
                if (arg.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("--version", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-v", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static int RunServer(string[] args)
        {
            // 0. Console capabilities, log level overrides, and the splash screen.
            Terminal.Initialize(args);
            Log.ConfigureFromArgs(args);
            // Start file logging immediately so startup problems are never lost; config.json
            // re-applies the operator's Logging settings once it has been loaded.
            Log.ConfigureFile(enabled: true, directory: "logs", keepDays: 7);
            Banner.Print();

            // Background-thread crashes still terminate the process; make sure they are reported in our format.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Log.Fatal("Runtime", "Unhandled exception on a background thread; the server is terminating", e.ExceptionObject as Exception);
                Log.WriteCrashDump("UnhandledException", e.ExceptionObject as Exception);
                TuiApp.EmergencyRestoreTerminal();
            };

            try
            {
                Run(args);
                if (RestartRequested)
                {
                    if (string.Equals(Environment.GetEnvironmentVariable("VALLEY_WATCHDOG"), "1", StringComparison.Ordinal))
                    {
                        Log.Info("Restart", "已请求重启，交由 Watchdog 拉起新进程。");
                        return Relauncher.WatchdogRestartExitCode;
                    }

                    Relauncher.Spawn(Environment.ProcessId);
                }
                return 0;
            }
            catch (StartupException ex)
            {
                // Setup problems (missing Content, unwritable directory, ...) are operator-facing;
                // print the instructions without a stack trace so they do not look like a crash.
                Terminal.HidePrompt();
                TuiApp.Stop();
                Log.Error("Startup", ex.Message);
                return 1;
            }
            catch (Exception ex)
            {
                Terminal.HidePrompt();
                TuiApp.Stop();
                Log.Fatal("Runtime", "The server stopped because of an unrecoverable error", ex);
                Log.WriteCrashDump("FatalError", ex);

                // Best effort: never leave the last session's progress unsaved just because the
                // simulation loop exited through an exception.
                try
                {
                    if (ActiveServer != null)
                        PerformGracefulShutdown(ActiveServer);
                    else if (!string.IsNullOrWhiteSpace(SaveManager.ActiveWorldFolder))
                        SaveManager.WriteWorldSave();
                }
                catch (Exception shutdownEx)
                {
                    Log.Error("Shutdown", "Emergency save after a fatal error also failed", shutdownEx);
                }

                return 1;
            }
        }

        private static void Run(string[] args)
        {
            var startupClock = System.Diagnostics.Stopwatch.StartNew();

            // 1. Load layered configuration and select target world folder.
            ServerConfig config = ConfigLoader.Load(args);
            Log.Info("Instance", $"实例：{InstanceContext.Name}（{InstanceContext.Id}） · 目录 {InstanceContext.Root}");
            foreach (string message in InstanceStore.DrainStartupMessages())
                Log.Info("Instance", message);
            bool nonInteractive = Environment.GetEnvironmentVariable("VALLEY_NON_INTERACTIVE") == "1" ||
                                  Environment.GetEnvironmentVariable("VALLEY_WATCHDOG") == "1";
            foreach (string argument in args)
            {
                if (argument.Equals("--non-interactive", StringComparison.OrdinalIgnoreCase))
                    nonInteractive = true;
            }
            SaveSelection.Resolve(config, canPrompt: !Console.IsInputRedirected && !nonInteractive);

            // 1.2. Take over the screen when running on a real terminal so startup progress,
            //      player list and logs are visible in one dashboard.
            TuiApp.TryStart(args, config);

            // 1.5. Discover plugin assemblies (they initialize once the world is ready).
            PluginHost.LoadAll(config);

            // 2. Initialize headless Stardew Valley runtime, native LZ4, and data catalogs.
            HeadlessRuntime.Initialize();

            // 2.5. Load standard SMAPI mods beside the plugins. When the SMAPI content pipeline is
            //      enabled this also reloads the data catalogs, so mod asset edits apply before any
            //      world objects/NPCs are created.
            SmapiModHost.Initialize(config);

            // 2.6. Let plugins patch the final data catalogs before any world objects/NPCs are created.
            PluginHost.ApplyDataPatches();

            // 3. Construct or load the world and its canonical location roots.
            WorldManager.InitializeWorld(config.Paths.WorldSave);

            // 4. Start Lidgren UDP transport & attach dedicated IGameServer adapter.
            ServerConfig.NetworkSection netCfg = config.Network;
            var peerConfig = new NetPeerConfiguration("StardewValley")
            {
                Port = netCfg.Port,
                ConnectionTimeout = netCfg.ConnectionTimeoutSeconds,
                PingInterval = netCfg.PingIntervalSeconds,
                MaximumConnections = netCfg.MaxConnections,
                MaximumTransmissionUnit = netCfg.MaximumTransmissionUnit,
                UseMessageRecycling = true
            };
            peerConfig.EnableMessageType(NetIncomingMessageType.DiscoveryRequest);
            peerConfig.EnableMessageType(NetIncomingMessageType.ConnectionApproval);

            var lidgrenServer = new NetServer(peerConfig);
            try
            {
                lidgrenServer.Start();
            }
            catch (Exception ex)
            {
                // A busy port is the most common startup failure; report it as a setup problem
                // instead of letting it surface as an unhandled exception with a stack trace.
                throw new StartupException(
                    $"无法在 UDP {peerConfig.Port} 端口启动服务端：{ex.Message}\n" +
                    "常见原因：端口已被另一个服务端实例或其它程序占用。\n" +
                    "处理：关闭占用该端口的程序，或在 config.json / 启动参数 --port 里换一个端口。\n" +
                    $"Could not bind UDP port {peerConfig.Port}. Close the process using it or choose another port.");
            }

            var gameServer = new HeadlessGameServer(lidgrenServer);
            Game1.server = gameServer;
            Log.Info("Net", $"Lidgren transport listening on UDP port {peerConfig.Port}.");

            // 5. Register operator commands & shutdown hooks, then enter simulation loop.
            ActiveServer = gameServer;
            RegisterBuiltInCommands();
            RemoteApi.Start();
            UpdateChecker.CheckOnStartupAsync();
            FrpManager.AutoStartIfConfigured();

            using CancellationTokenSource shutdown = ShutdownRequest;
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                RequestGracefulShutdown("Ctrl+C");
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                RequestGracefulShutdown("process exit");
                TuiApp.EmergencyRestoreTerminal();
            };

            if (TuiApp.IsActive)
            {
                Log.Info("Server", $"Ready on UDP {peerConfig.Port} · world {SaveManager.ActiveWorldFolder} · up to {config.World.MaxFarmhands} farmhands");
            }
            else
            {
                Banner.PrintReady(startupClock.Elapsed, peerConfig.Port, SaveManager.ActiveWorldFolder, config.World.MaxFarmhands);
            }

            RulesEngine.Initialize();
            PluginHost.StartAll(peerConfig.Port);
            SmapiModHost.Start();
            if (!TuiApp.IsActive)
            {
                ConsoleCommandReader.Start(CommandRegistry.AllNames);
                if (Terminal.SupportsLivePrompt)
                    Terminal.WriteLine("提示：按 F6 切换到 TUI 模式（全屏面板）。");
            }

            SimulationLoop.RunUntilShutdown(gameServer, shutdown.Token);
            PerformGracefulShutdown(gameServer);
        }
    }

    /// <summary>
    /// A startup precondition failed (missing game Content, unwritable directory, ...).
    /// The message is written for the operator, so it is reported without a stack trace.
    /// </summary>
    internal sealed class StartupException : Exception
    {
        public StartupException(string message)
            : base(message)
        {
        }
    }

    /// <summary>Opens WebUI URLs in the system default browser and normalizes bind addresses.</summary>
    internal static class WebUiLauncher
    {
        internal static string NormalizeHost(string? bindAddress)
        {
            string bind = (bindAddress ?? "").Trim();
            if (bind.Length == 0 ||
                bind is "0.0.0.0" or "::" or "[::]" or "*" or "+" or "localhost")
            {
                return "127.0.0.1";
            }
            return bind;
        }

        internal static bool Open(string url, out string error)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
