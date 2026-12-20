using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace ValleyRain
{
    /// <summary>
    /// Minecraft-style EULA gate: the release ships a complete EULA.txt beside the executable;
    /// the operator must read it and change the acceptance fields from false to true before the
    /// server or panel is allowed to start.
    /// </summary>
    internal static class Eula
    {
        internal const string FileName = "EULA.txt";

        private static readonly string[] RequiredKeys =
        {
            "eula",
            "acceptable_use",
            "third_party_notice",
            "server_responsibility"
        };

        internal static string FilePath => Path.Combine(InstanceContext.SharedRoot, FileName);

        /// <summary>Returns true when the operator accepted every required clause in EULA.txt.</summary>
        internal static bool EnsureAccepted(out string message)
        {
            string path = FilePath;
            bool created = false;
            if (!File.Exists(path))
            {
                try
                {
                    File.WriteAllText(path, LoadTemplate(), new UTF8Encoding(false));
                    created = true;
                }
                catch (Exception ex)
                {
                    message =
                        "无法创建 EULA.txt，无法启动 ValleyRain：" + ex.Message + Environment.NewLine +
                        "请确认程序目录可写后重试。";
                    return false;
                }
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                        continue;

                    int equals = line.IndexOf('=');
                    if (equals <= 0)
                        continue;

                    string key = line[..equals].Trim();
                    string value = line[(equals + 1)..].Trim();
                    if (RequiredKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                        values[key] = value;
                }
            }
            catch (Exception ex)
            {
                message = "读取 EULA.txt 失败：" + ex.Message + Environment.NewLine + "请检查文件权限后重试。";
                return false;
            }

            var notAccepted = new List<string>();
            foreach (string key in RequiredKeys)
            {
                if (!values.TryGetValue(key, out string? value) || !IsAccepted(value))
                    notAccepted.Add(key);
            }

            if (notAccepted.Count == 0)
            {
                message = "";
                return true;
            }

            var sb = new StringBuilder();
            sb.AppendLine(created
                ? "已生成 EULA.txt，但你需要先阅读并同意协议才能启动 ValleyRain。"
                : "你需要先同意 EULA.txt 中的协议才能启动 ValleyRain。");
            sb.AppendLine("协议文件：" + path);
            sb.AppendLine("请完整阅读协议内容，并把以下确认项从 false 改为 true（也支持 T / 1 / yes / 是）：");
            foreach (string key in notAccepted)
                sb.AppendLine("  " + key + "=true");
            sb.AppendLine();
            sb.AppendLine("English: You need to agree to the EULA in order to run ValleyRain.");
            sb.AppendLine("Open " + path + ", read it, and set all acceptance fields above to true.");
            message = sb.ToString().TrimEnd();
            return false;
        }

        /// <summary>True when it makes sense to show the interactive "please accept the EULA" screen.</summary>
        internal static bool CanPromptInteractively(string[] args)
        {
            if (Console.IsInputRedirected || Console.IsOutputRedirected)
                return false;
            if (Environment.GetEnvironmentVariable("VALLEY_NON_INTERACTIVE") == "1" ||
                Environment.GetEnvironmentVariable("VALLEY_WATCHDOG") == "1")
            {
                return false;
            }
            foreach (string arg in args)
            {
                if (arg.Equals("--non-interactive", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Opens the main program, shows why it is not starting yet, and waits until the operator
        /// accepts every clause in EULA.txt (O opens the file, Enter re-checks, Q/Esc exits).
        /// Returns true when accepted, false when the operator chose to quit.
        /// </summary>
        internal static bool WaitForAcceptance()
        {
            string notice = "";
            while (true)
            {
                bool accepted = EnsureAccepted(out string message);
                RenderPrompt(message, notice);
                if (accepted)
                {
                    Console.WriteLine();
                    Console.WriteLine("已确认同意 EULA.txt，正在继续启动 ValleyRain…");
                    return true;
                }

                ConsoleKeyInfo key;
                try
                {
                    key = Console.ReadKey(intercept: true);
                }
                catch
                {
                    return false;
                }

                if (key.Key == ConsoleKey.O)
                {
                    notice = TryOpenEulaFile()
                        ? "已打开 EULA.txt：修改并保存后回到本窗口，按 Enter 重新检查。"
                        : "无法自动打开 EULA.txt，请手动打开上面显示的路径。";
                }
                else if (key.Key is ConsoleKey.Enter or ConsoleKey.R)
                {
                    if (EnsureAccepted(out _))
                    {
                        Console.WriteLine();
                        Console.WriteLine("已确认同意 EULA.txt，正在继续启动 ValleyRain…");
                        return true;
                    }
                    notice = "仍未同意：请确保所有确认项都已改为 true 并保存文件，然后按 Enter 重新检查。";
                }
                else if (key.Key is ConsoleKey.Q or ConsoleKey.Escape)
                {
                    return false;
                }
            }
        }

        private static void RenderPrompt(string message, string notice)
        {
            try
            {
                Console.Clear();
            }
            catch
            {
                Console.WriteLine();
            }

            try
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
            }
            catch
            {
            }

            Console.WriteLine("╔══════════════════════════════════════════════════════════════════╗");
            Console.WriteLine("║              ValleyRain · 协议尚未同意（未启动）                 ║");
            Console.WriteLine("╚══════════════════════════════════════════════════════════════════╝");
            Console.ResetColor();
            Console.WriteLine();
            Console.WriteLine("主程序已打开，但在同意 EULA.txt 之前不会启动服务端或面板。");
            Console.WriteLine();
            Console.WriteLine(message);
            Console.WriteLine();

            if (!string.IsNullOrEmpty(notice))
            {
                try
                {
                    Console.ForegroundColor = ConsoleColor.Cyan;
                }
                catch
                {
                }
                Console.WriteLine(notice);
                Console.WriteLine();
                Console.ResetColor();
            }

            try
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
            }
            catch
            {
            }
            Console.WriteLine("  [O] 打开 EULA.txt      [Enter / R] 重新检查      [Q / Esc] 退出");
            Console.ResetColor();
        }

        private static bool TryOpenEulaFile()
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = FilePath,
                    UseShellExecute = true
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAccepted(string? value)
        {
            string text = (value ?? "").Trim().Trim('"', '\'').ToLowerInvariant();
            return text is "true" or "t" or "1" or "yes" or "y" or "是" or "同意";
        }

        private static string LoadTemplate()
        {
            try
            {
                using Stream? stream = typeof(Eula).Assembly.GetManifestResourceStream("ValleyRain.EULA.txt");
                if (stream != null)
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    return reader.ReadToEnd();
                }
            }
            catch
            {
                // Fall through to the minimal template below.
            }

            return "ValleyRain EULA\n\n" +
                   "同意全部条款后，把下列字段改为 true 再启动：\n" +
                   "eula=false\nacceptable_use=false\nthird_party_notice=false\nserver_responsibility=false\n";
        }
    }
}
