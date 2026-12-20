using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ValleyRain
{
    /// <summary>
    /// Launches the bundled Textm (basic text editor) for files inside one instance directory.
    /// WebUI/panel open a GUI window on this machine; the TUI temporarily hands over its console.
    /// </summary>
    internal static class TextEditorLauncher
    {
        internal static string EditorPath =>
            InstanceContext.ResolveShared(Path.Combine("tools", "textm.exe"));

        internal static bool TryResolveFile(
            string root,
            string? requested,
            out string relative,
            out string fullPath,
            out string error)
        {
            relative = "";
            fullPath = "";
            error = "";

            string text = (requested ?? "").Trim().Trim('"');
            if (text.Length == 0)
                text = "config.json";

            text = text.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(text))
            {
                error = "请输入实例目录内的相对路径（例如 config.json）。";
                return false;
            }

            string rootFull = Path.GetFullPath(root);
            string candidate = Path.GetFullPath(Path.Combine(rootFull, text));
            string prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "文件路径不能超出实例目录。";
                return false;
            }
            if (Directory.Exists(candidate))
            {
                error = "请指定文件而不是目录：" + text;
                return false;
            }
            if (!File.Exists(candidate))
            {
                error = "文件不存在：" + text;
                return false;
            }

            relative = Path.GetRelativePath(rootFull, candidate);
            fullPath = candidate;
            return true;
        }

        private static readonly HashSet<string> EditableExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".json", ".txt", ".ini", ".toml", ".yaml", ".yml", ".xml", ".md", ".cfg", ".conf",
            ".properties", ".csv", ".tsv", ".js", ".ts", ".css", ".html", ".cs", ".lua", ".sql",
            ".bat", ".cmd", ".ps1", ".sh"
        };

        private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
        {
            "logs", "backups", ".trash", ".incoming", "bin", "obj", ".git", "Content", "webui", "tools",
            "nexus-browser"
        };

        /// <summary>Lists text-like files inside an instance directory for the editor picker.</summary>
        internal static List<string> ListEditableFiles(string root, int limit = 300)
        {
            var results = new List<string>();
            string rootFull;
            try
            {
                rootFull = Path.GetFullPath(root);
            }
            catch
            {
                return results;
            }
            if (!Directory.Exists(rootFull))
                return results;

            void Visit(string directory, int depth)
            {
                if (results.Count >= limit || depth > 4)
                    return;

                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly);
                }
                catch
                {
                    return;
                }

                foreach (string file in files)
                {
                    if (results.Count >= limit)
                        return;
                    if (!EditableExtensions.Contains(Path.GetExtension(file)))
                        continue;
                    results.Add(Path.GetRelativePath(rootFull, file).Replace('\\', '/'));
                }

                if (results.Count >= limit)
                    return;

                IEnumerable<string> directories;
                try
                {
                    directories = Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly);
                }
                catch
                {
                    return;
                }

                foreach (string child in directories)
                {
                    string name = Path.GetFileName(child);
                    if (SkippedDirectories.Contains(name) || name.StartsWith('.'))
                        continue;
                    Visit(child, depth + 1);
                }
            }

            Visit(rootFull, 0);
            results.Sort(StringComparer.OrdinalIgnoreCase);
            return results;
        }

        private static bool TryResolveEditor(out string executable, out string error)
        {
            executable = EditorPath;
            if (File.Exists(executable))
            {
                error = "";
                return true;
            }

            error = "未找到内置文本编辑器 tools/textm.exe，请确认发布包完整。";
            return false;
        }

        /// <summary>Opens the GUI editor window on the machine running ValleyRain.</summary>
        internal static bool OpenGui(string root, string? requested, out string message)
        {
            if (!TryResolveEditor(out string executable, out string error))
            {
                message = error;
                return false;
            }
            if (!TryResolveFile(root, requested, out string relative, out string fullPath, out error))
            {
                message = error;
                return false;
            }

            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = Path.GetFullPath(root),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add("--gui");
                start.ArgumentList.Add(fullPath);
                Process.Start(start);
                message = $"已打开内置文本编辑器（Textm 精简版）：{relative}";
                return true;
            }
            catch (Exception ex)
            {
                message = "启动文本编辑器失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>Runs the TUI editor inheriting the current console and waits until it exits.</summary>
        internal static bool RunTui(string root, string? requested, out string message, Func<bool>? keepRunning = null)
        {
            if (!TryResolveEditor(out string executable, out string error))
            {
                message = error;
                return false;
            }
            if (!TryResolveFile(root, requested, out string relative, out string fullPath, out error))
            {
                message = error;
                return false;
            }

            try
            {
                var start = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = Path.GetFullPath(root),
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                start.ArgumentList.Add("--tui");
                start.ArgumentList.Add(fullPath);
                using Process? process = Process.Start(start);
                if (process == null)
                {
                    message = "启动文本编辑器失败。";
                    return false;
                }

                if (keepRunning == null)
                {
                    process.WaitForExit();
                }
                else
                {
                    while (true)
                    {
                        if (process.WaitForExit(150))
                            break;
                        if (!keepRunning())
                        {
                            try
                            {
                                if (!process.HasExited)
                                    process.Kill(entireProcessTree: true);
                                process.WaitForExit(1500);
                            }
                            catch
                            {
                            }
                            ValleyRain.Cli.Tui.TuiInputReader.ForceRestoreConsoleMode();
                            message = $"服务端正在停止，已关闭文本编辑器：{relative}";
                            return false;
                        }
                    }
                }

                message = $"已关闭文本编辑器：{relative}";
                return true;
            }
            catch (Exception ex)
            {
                message = "启动文本编辑器失败：" + ex.Message;
                return false;
            }
        }
    }
}
