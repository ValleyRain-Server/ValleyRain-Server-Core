#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;

namespace ValleyRain
{
    /// <summary>
    /// Capability names a plugin can declare in <c>plugin.json</c>. Plugins that declare
    /// nothing keep the historical behaviour (everything allowed) but a warning is logged.
    /// </summary>
    public static class PluginPermissions
    {
        /// <summary>Send chat lines to players or the whole server.</summary>
        public const string Chat = "chat";

        /// <summary>Read player state, teleport, kick, change stamina/money/friendship.</summary>
        public const string Players = "players";

        /// <summary>Read/modify locations, objects, weather, time and saves.</summary>
        public const string World = "world";

        /// <summary>Run server commands through the plugin API.</summary>
        public const string Commands = "commands";

        /// <summary>Run privileged commands (stop, ban, op, plugins, save, ...).</summary>
        public const string CommandsAdmin = "commands.admin";

        /// <summary>Expose WebUI panels and handle panel actions.</summary>
        public const string Web = "web";

        /// <summary>Patch game data catalogs before the world is created.</summary>
        public const string Content = "content";

        /// <summary>Grants every capability.</summary>
        public const string All = "*";

        public static readonly string[] Known = { Chat, Players, World, Commands, CommandsAdmin, Web, Content, All };

        /// <summary>
        /// Parses a declaration list. An empty list means "unspecified": every capability is
        /// granted so old plugins keep working; call <see cref="IsExplicit"/> to detect it.
        /// </summary>
        public static HashSet<string> Parse(IEnumerable<string>? declared)
        {
            var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (declared == null)
            {
                granted.Add(All);
                return granted;
            }

            foreach (string raw in declared)
            {
                string value = (raw ?? "").Trim();
                if (value.Length == 0)
                    continue;
                granted.Add(value);
            }

            if (granted.Count == 0)
                granted.Add(All);
            return granted;
        }

        public static bool IsExplicit(IEnumerable<string>? declared)
        {
            if (declared == null)
                return false;
            foreach (string raw in declared)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                    return true;
            }
            return false;
        }

        /// <summary>True when <paramref name="granted"/> allows <paramref name="required"/>.</summary>
        public static bool Grants(HashSet<string> granted, string required)
        {
            if (granted.Contains(All))
                return true;
            if (granted.Contains(required))
                return true;
            // 管理员命令权限包含基础命令权限。
            if (string.Equals(required, Commands, StringComparison.OrdinalIgnoreCase) &&
                granted.Contains(CommandsAdmin))
            {
                return true;
            }
            return false;
        }

        /// <summary>Warns about unknown names so typos in plugin.json are easy to spot.</summary>
        public static void WarnUnknown(string pluginName, IEnumerable<string> declared)
        {
            foreach (string raw in declared)
            {
                string value = (raw ?? "").Trim();
                if (value.Length == 0)
                    continue;
                if (Array.FindIndex(Known, known => string.Equals(known, value, StringComparison.OrdinalIgnoreCase)) < 0)
                    Log.Warn("Plugins", $"插件 '{pluginName}' 声明了未知权限 '{value}'（可用：{string.Join(", ", Known)}）。");
            }
        }
    }

    /// <summary>
    /// Permission gate for <c>RunCommand</c> / <c>Commands.Execute</c>. The required capability
    /// is derived from the command's registered tier instead of a hardcoded name list, so
    /// operator-only and console-only commands can never be reached with just <c>commands</c>.
    /// </summary>
    internal static class PluginCommandGuard
    {
        public static string? Check(string commandLine, PluginAccess access)
        {
            if (!access.Has(PluginPermissions.Commands))
                return "ERROR: " + access.Denied(PluginPermissions.Commands);

            string line = (commandLine ?? "")
                .Replace("\uFEFF", "", StringComparison.Ordinal)
                .Replace("\u200B", "", StringComparison.Ordinal)
                .Trim()
                .TrimStart('/')
                .Trim();
            if (line.Length == 0)
                return null;

            string[] tokens = ServerCommandRegistry.Tokenize(line);
            if (tokens.Length == 0)
                return null;

            // Tokenize handles quotes exactly like the real command dispatcher, so
            // `"plugins" stats` resolves to `plugins` instead of bypassing the permission check.
            // Normalize the same way as Program.ExecuteCommand (which strips leading '/'),
            // otherwise `"/stop"` is not found here and later runs as the privileged `stop`.
            string head = tokens[0]
                .Replace("\uFEFF", "", StringComparison.Ordinal)
                .Replace("\u200B", "", StringComparison.Ordinal)
                .Trim()
                .TrimStart('/')
                .Trim();
            if (head.Length == 0)
                return null;

            ServerCommand? command = Program.CommandRegistry.Find(head);
            bool privileged = command != null &&
                              (command.Scope == CommandScope.ConsoleOnly ||
                               command.Permission >= CommandPermission.Operator);

            if (privileged && !access.Has(PluginPermissions.CommandsAdmin))
                return "ERROR: " + access.Denied(PluginPermissions.CommandsAdmin);

            return null;
        }
    }
}
