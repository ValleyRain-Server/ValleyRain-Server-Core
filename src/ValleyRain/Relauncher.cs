#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace ValleyRain
{
    /// <summary>
    /// Restarts the server without an external supervisor: a short-lived helper process waits
    /// for the old server to exit, then launches the same executable with the original arguments.
    /// Under <c>--watchdog</c> the server instead exits with code 75 so the watchdog restarts it.
    /// </summary>
    internal static class Relauncher
    {
        private const string HelperFlag = "--relaunch-helper";
        internal const int WatchdogRestartExitCode = 75;

        public static bool IsHelper(string[] args) =>
            args.Length > 0 && string.Equals(args[0], HelperFlag, StringComparison.OrdinalIgnoreCase);

        public static void Spawn(int waitForProcessId)
        {
            try
            {
                string processPath = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(processPath))
                    return;

                string[] original = Environment.GetCommandLineArgs();
                bool viaDotnet = string.Equals(
                    Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);

                var startInfo = new ProcessStartInfo
                {
                    FileName = processPath,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add(HelperFlag);
                startInfo.ArgumentList.Add(waitForProcessId.ToString());
                startInfo.ArgumentList.Add("--");

                // "dotnet ValleyRain.dll" needs the dll path as the first argument again.
                if (viaDotnet && original.Length > 0)
                    startInfo.ArgumentList.Add(original[0]);

                for (int i = 1; i < original.Length; i++)
                {
                    if (string.Equals(original[i], "--watchdog", StringComparison.OrdinalIgnoreCase))
                        continue;
                    startInfo.ArgumentList.Add(original[i]);
                }

                using Process? helper = Process.Start(startInfo);
                Log.Info("Restart", "已启动重启助手，等待旧进程退出后重新拉起服务端。");
            }
            catch (Exception ex)
            {
                Log.Error("Restart", $"无法启动重启助手：{ex.Message}");
            }
        }

        public static int RunHelper(string[] args)
        {
            // --relaunch-helper <pid> -- <original server arguments...>
            if (args.Length < 3 || args[2] != "--")
                return 1;

            if (!int.TryParse(args[1], out int pid))
                return 1;

            try
            {
                bool exited = true;
                try
                {
                    using Process process = Process.GetProcessById(pid);
                    exited = process.WaitForExit(60000);
                }
                catch
                {
                    // The old process already exited.
                }

                if (!exited)
                {
                    WriteLog($"等待旧进程 {pid} 退出超时，已取消重启以避免双开服务端。");
                    return 1;
                }

                Thread.Sleep(1200);

                string processPath = Environment.ProcessPath ?? "";
                if (string.IsNullOrEmpty(processPath))
                    return 1;

                var startInfo = new ProcessStartInfo
                {
                    FileName = processPath,
                    UseShellExecute = false,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                startInfo.Environment["VALLEY_NON_INTERACTIVE"] = "1";
                foreach (string argument in args.Skip(3))
                    startInfo.ArgumentList.Add(argument);

                using Process? restarted = Process.Start(startInfo);
                WriteLog("服务端已重新启动。");
                return 0;
            }
            catch (Exception ex)
            {
                WriteLog($"重启失败：{ex}");
                return 1;
            }
        }

        private static void WriteLog(string message)
        {
            try
            {
                string directory = ResolveLogDirectory(Environment.GetCommandLineArgs());
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, "relaunch.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }

        private static string ResolveLogDirectory(string[] commandLine)
        {
            int separator = Array.IndexOf(commandLine, "--");
            string[] serverArgs = separator >= 0 && separator + 1 < commandLine.Length
                ? commandLine[(separator + 1)..]
                : commandLine;
            string id = InstanceStore.ReadInstanceArgument(serverArgs);
            if (InstanceStore.IsValidId(id) && Directory.Exists(InstanceStore.GetInstanceRoot(id)))
                return InstanceStore.GetLogDirectory(id);
            return InstanceContext.Resolve("logs");
        }
    }
}
