#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ValleyRain
{
    /// <summary>
    /// One command available on the server console and/or in-game chat.
    ///
    /// Handlers are invoked from the main loop thread, never from the reader thread,
    /// so a handler may safely touch game and network state.
    /// </summary>
    public sealed class ServerCommand
    {
        public ServerCommand(
            string name,
            string usage,
            string description,
            Action<CommandContext> handler,
            CommandPermission permission = CommandPermission.Player,
            CommandScope scope = CommandScope.All,
            params string[] aliases)
        {
            Name = name;
            Usage = usage;
            Description = description;
            Handler = handler;
            Permission = permission;
            Scope = scope;
            Aliases = aliases ?? Array.Empty<string>();
        }

        /// <summary>Primary name typed on the console or after '/' in chat.</summary>
        public string Name { get; }

        /// <summary>Alternative names accepted for this command.</summary>
        public IReadOnlyList<string> Aliases { get; }

        /// <summary>Usage line shown by <c>help</c>.</summary>
        public string Usage { get; }

        /// <summary>One-line description shown by <c>help</c>.</summary>
        public string Description { get; }

        /// <summary>Minimum permission tier required to run this command.</summary>
        public CommandPermission Permission { get; }

        /// <summary>Which entry points expose this command.</summary>
        public CommandScope Scope { get; }

        /// <summary>Executed on the main loop thread with the parsed arguments.</summary>
        public Action<CommandContext> Handler { get; }

        public bool IsAvailableIn(CommandSource source) => Scope switch
        {
            CommandScope.ConsoleOnly => source == CommandSource.Console,
            CommandScope.InGameOnly => source == CommandSource.InGame,
            _ => true
        };
    }

    /// <summary>
    /// Ordered set of commands. Names and aliases are matched case-insensitively.
    /// </summary>
    public sealed class ServerCommandRegistry
    {
        private readonly object sync = new();
        private readonly List<ServerCommand> commands = new List<ServerCommand>();

        /// <summary>Registered commands, in registration order (snapshot).</summary>
        public IReadOnlyList<ServerCommand> Commands
        {
            get
            {
                lock (sync)
                    return commands.ToArray();
            }
        }

        /// <summary>
        /// Adds a command. The first definition of a name wins, so a duplicate is
        /// reported and ignored instead of silently shadowing the original.
        /// </summary>
        public void Register(ServerCommand command)
        {
            if (command == null)
            {
                throw new ArgumentNullException(nameof(command));
            }
            lock (sync)
            {
                if (FindUnlocked(command.Name) != null)
                {
                    Log.Warn("Commands", $"'{command.Name}' is already registered; keeping the existing definition.");
                    return;
                }

                commands.Add(command);
            }
        }

        /// <summary>Removes a previously registered command (used when a plugin unloads).</summary>
        public bool Unregister(ServerCommand command)
        {
            lock (sync)
                return commands.Remove(command);
        }

        /// <summary>Finds a command by name or alias, ignoring case.</summary>
        public ServerCommand? Find(string name)
        {
            lock (sync)
                return FindUnlocked(name);
        }

        private ServerCommand? FindUnlocked(string name)
        {
            foreach (ServerCommand command in commands)
            {
                if (string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return command;
                }
                foreach (string alias in command.Aliases)
                {
                    if (string.Equals(alias, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return command;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Splits a command line into arguments on whitespace. Double quotes group
        /// words, so <c>say "hello world"</c> produces two arguments. An empty quoted
        /// string is preserved as an empty argument.
        ///
        /// A byte order mark is ignored: terminals and pipes that emit UTF-8 with a BOM
        /// would otherwise prefix it to the first command name and make that command
        /// permanently unrecognisable.
        /// </summary>
        public static string[] Tokenize(string line)
        {
            var tokens = new List<string>();
            if (string.IsNullOrWhiteSpace(line))
            {
                return Array.Empty<string>();
            }

            var current = new StringBuilder();
            bool inQuotes = false;
            bool hasContent = false;

            foreach (char c in line)
            {
                if (c == '\uFEFF')
                {
                    continue;
                }
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    // Track that a (possibly empty) quoted argument was supplied.
                    hasContent = true;
                    continue;
                }
                if (!inQuotes && char.IsWhiteSpace(c))
                {
                    if (hasContent)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        hasContent = false;
                    }
                    continue;
                }

                current.Append(c);
                hasContent = true;
            }

            if (hasContent)
            {
                tokens.Add(current.ToString());
            }
            return tokens.ToArray();
        }

        /// <summary>Prints every command the viewer may run from the given entry point.</summary>
        public void PrintHelp(ICommandOutput output, CommandPermission viewer, CommandSource source)
        {
            ServerCommand[] snapshot;
            lock (sync)
                snapshot = commands.ToArray();
            List<ServerCommand> visible = snapshot
                .Where(command => command.IsAvailableIn(source) && viewer >= command.Permission)
                .ToList();

            if (visible.Count == 0)
            {
                output.Write("没有可用的命令。");
                return;
            }

            string prefix = source == CommandSource.InGame ? "/" : "";
            output.Write($"可用命令（{visible.Count}）：");
            foreach (ServerCommand command in visible)
            {
                string aliases = command.Aliases.Count > 0
                    ? $"（别名：{string.Join(", ", command.Aliases)}）"
                    : "";
                string tier = command.Permission == CommandPermission.Operator ? " [OP]"
                    : command.Permission == CommandPermission.Console ? " [控制台]" : "";
                output.Write($"{prefix}{command.Usage}{tier} - {command.Description}{aliases}");
            }
            output.Write(source == CommandSource.InGame
                ? "提示：OP 命令需要管理员权限，可让服主在控制台执行 op <你的名字>。"
                : "提示：输入 help <命令> 可查看单条用法。");
        }

        /// <summary>Every primary name and alias, for Tab completion.</summary>
        public IEnumerable<string> AllNames()
        {
            ServerCommand[] snapshot;
            lock (sync)
                snapshot = commands.ToArray();
            foreach (ServerCommand command in snapshot)
            {
                yield return command.Name;
                foreach (string alias in command.Aliases)
                    yield return alias;
            }
        }
    }
}
