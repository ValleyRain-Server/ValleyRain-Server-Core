using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using StardewModdingAPI;
using StardewModdingAPI.Framework;

namespace ValleyRain.Smapi
{
    /// <summary>One installed mod: its metadata, instance and per-mod host state.</summary>
    internal sealed class SmapiModState
    {
        public SmapiModState(IModMetadata metadata, SmapiMonitor monitor)
        {
            Metadata = metadata;
            Monitor = monitor;
        }

        public IModMetadata Metadata { get; }

        public SmapiMonitor Monitor { get; }

        public Mod? Instance { get; set; }

        public SmapiCommandHelper? Commands { get; set; }

        /// <summary>The mod's content helper, used to attach the SMAPI pipeline manager later.</summary>
        public SmapiModContentHelper? ContentHelper { get; set; }

        /// <summary>The mod's Entry ran and no failure was recorded.</summary>
        public bool Loaded { get; set; }

        /// <summary>The folder is disabled through SMAPI's dot-prefix convention.</summary>
        public bool Disabled { get; set; }

        public string? Error { get; set; }

        public string Id => Metadata.Manifest?.UniqueID?.Trim() ?? Metadata.DisplayName;
    }

    /// <summary>Aggregate counters for <c>mods stats</c>, the TUI and the Web UI.</summary>
    internal sealed class SmapiHostStatistics
    {
        public bool Enabled { get; init; }
        public bool Started { get; init; }
        public string ModsRoot { get; init; } = "";
        public int Total { get; init; }
        public int Loaded { get; init; }
        public int Disabled { get; init; }
        public int Failed { get; init; }
        public int ContentPacks { get; init; }
        public int Commands { get; init; }
        public uint Ticks { get; init; }
        public int Seconds { get; init; }
        public int GameLaunched { get; init; }
        public int SaveLoaded { get; init; }
        public int DayStarted { get; init; }
        public int TimeChanged { get; init; }
        public int DayEnding { get; init; }
        public int Saving { get; init; }
        public int Saved { get; init; }
        public int PeerConnected { get; init; }
        public int PeerDisconnected { get; init; }
        public int Warped { get; init; }
        public int InventoryChanged { get; init; }
        public int LevelChanged { get; init; }
        public DateTime StartedAtUtc { get; init; }

        public TimeSpan Uptime => StartedAtUtc == default ? TimeSpan.Zero : DateTime.UtcNow - StartedAtUtc;
    }

    /// <summary>Read-only description of one installed mod, shared by the console, TUI and Web UI.</summary>
    internal sealed class SmapiModInfo
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Author { get; init; } = "";
        public string Description { get; init; } = "";
        public string Version { get; init; } = "";
        public string Folder { get; init; } = "";
        public string DirectoryPath { get; init; } = "";
        public string EntryDll { get; init; } = "";
        public string Error { get; init; } = "";
        public bool Loaded { get; init; }
        public bool Disabled { get; init; }
        public string ConfigPath { get; init; } = "";
        public bool HasConfig { get; init; }
        public IReadOnlyList<string> Commands { get; init; } = Array.Empty<string>();
        public IReadOnlyList<SmapiModDependencyInfo> Dependencies { get; init; } = Array.Empty<SmapiModDependencyInfo>();

        /// <summary>Loaded / Disabled / Failed, matching the plugin dashboard's status strings.</summary>
        public string Status => Loaded ? "Loaded" : Disabled ? "Disabled" : "Failed";

        internal ISemanticVersion? VersionValue { get; init; }
    }

    /// <summary>One manifest dependency together with its resolution result.</summary>
    internal sealed class SmapiModDependencyInfo
    {
        public string UniqueId { get; init; } = "";
        public string MinimumVersion { get; init; } = "";
        public bool IsRequired { get; init; }
        public string ProviderVersion { get; init; } = "";
        public bool Satisfied { get; init; }
        public string Problem { get; init; } = "";

        public string Spec => string.IsNullOrWhiteSpace(MinimumVersion)
            ? UniqueId
            : $"{UniqueId} >= {MinimumVersion}";
    }

    /// <summary>One dependency edge in the mod graph.</summary>
    internal sealed class SmapiDependencyLink
    {
        public string Owner { get; init; } = "";
        public string OwnerId { get; init; } = "";
        public string Target { get; init; } = "";
        public string Spec { get; init; } = "";
        public bool IsRequired { get; init; }
        public string ProviderVersion { get; init; } = "";
        public bool Satisfied { get; init; }
    }

    /// <summary>Result of analysing every mod manifest's dependency edges.</summary>
    internal sealed class SmapiDependencyReport
    {
        public IReadOnlyList<SmapiModInfo> Mods { get; init; } = Array.Empty<SmapiModInfo>();
        public IReadOnlyList<SmapiDependencyLink> Links { get; init; } = Array.Empty<SmapiDependencyLink>();
        public IReadOnlyList<string> Issues { get; init; } = Array.Empty<string>();
        public int Required { get; init; }
        public int Optional { get; init; }
    }

    /// <summary>
    /// Management surface shared by the <c>mods</c> command, the TUI dashboard and the Web UI:
    /// descriptors, dependency graph analysis, enable/disable and config inspection.
    /// </summary>
    internal static class SmapiModManager
    {
        private static readonly object SnapshotSync = new();
        private static readonly long SnapshotTtlMs = 1000;
        private static IReadOnlyList<SmapiModInfo>? _snapshot;
        private static long _snapshotAtMs;

        /// <summary>
        /// Describe every installed mod, including disabled and failed ones. The result is cached for
        /// one second because the TUI rebuilds it every 250ms and each entry touches the disk.
        /// </summary>
        internal static IReadOnlyList<SmapiModInfo> Snapshot()
        {
            lock (SnapshotSync)
            {
                if (_snapshot != null && Environment.TickCount64 - _snapshotAtMs < SnapshotTtlMs)
                    return _snapshot;
            }

            IReadOnlyList<SmapiModInfo> built = BuildSnapshot();

            lock (SnapshotSync)
            {
                _snapshot = built;
                _snapshotAtMs = Environment.TickCount64;
            }

            return built;
        }

        /// <summary>Drop the cached descriptors (enable/disable or reload changed the folder layout).</summary>
        internal static void InvalidateSnapshot()
        {
            lock (SnapshotSync)
            {
                _snapshot = null;
                _snapshotAtMs = 0;
            }
        }

        private static IReadOnlyList<SmapiModInfo> BuildSnapshot()
        {
            IReadOnlyList<SmapiModState> states = SmapiModHost.InstalledMods;

            // Resolve providers first so each descriptor is built exactly once below.
            var providers = new Dictionary<string, DependencyProvider>(StringComparer.OrdinalIgnoreCase);
            foreach (SmapiModState state in states)
            {
                IManifest? providerManifest = state.Metadata.Manifest;
                providers.TryAdd(state.Id, new DependencyProvider
                {
                    Version = providerManifest?.Version?.ToString() ?? "",
                    VersionValue = providerManifest?.Version,
                    Loaded = state.Loaded,
                    Disabled = state.Disabled,
                    Error = state.Error ?? ""
                });
            }

            var infos = new List<SmapiModInfo>(states.Count);
            foreach (SmapiModState state in states)
            {
                IManifest? manifest = state.Metadata.Manifest;
                string configPath = Path.Combine(state.Metadata.DirectoryPath, "config.json");
                IManifestDependency[] dependencies = manifest?.Dependencies ?? Array.Empty<IManifestDependency>();

                infos.Add(new SmapiModInfo
                {
                    Id = state.Id,
                    Name = state.Monitor.DisplayName,
                    Author = manifest?.Author ?? "",
                    Description = manifest?.Description ?? "",
                    Version = manifest?.Version?.ToString() ?? "",
                    VersionValue = manifest?.Version,
                    Folder = Path.GetFileName(state.Metadata.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar)),
                    DirectoryPath = state.Metadata.DirectoryPath,
                    EntryDll = manifest?.EntryDll ?? "",
                    Error = state.Error ?? "",
                    Loaded = state.Loaded,
                    Disabled = state.Disabled,
                    ConfigPath = configPath,
                    HasConfig = File.Exists(configPath),
                    Commands = state.Commands?.Commands.Select(command => command.Name).ToArray() ?? Array.Empty<string>(),
                    Dependencies = dependencies.Select(dependency => ResolveDependency(dependency, providers)).ToArray()
                });
            }

            return infos;
        }

        /// <summary>Analyse the mod dependency graph (providers, unmet requirements, optional edges).</summary>
        internal static SmapiDependencyReport Analyze()
        {
            IReadOnlyList<SmapiModInfo> mods = Snapshot();
            var links = new List<SmapiDependencyLink>();
            var issues = new List<string>();
            int required = 0, optional = 0;

            foreach (SmapiModInfo mod in mods)
            {
                foreach (SmapiModDependencyInfo dependency in mod.Dependencies)
                {
                    if (dependency.IsRequired)
                        required++;
                    else
                        optional++;

                    links.Add(new SmapiDependencyLink
                    {
                        Owner = mod.Name,
                        OwnerId = mod.Id,
                        Target = dependency.UniqueId,
                        Spec = dependency.Spec,
                        IsRequired = dependency.IsRequired,
                        ProviderVersion = dependency.ProviderVersion,
                        Satisfied = dependency.Satisfied
                    });

                    if (!dependency.Satisfied && dependency.IsRequired)
                        issues.Add($"{mod.Name}（{mod.Id}）需要 {dependency.Spec}：{dependency.Problem}");
                }
            }

            return new SmapiDependencyReport
            {
                Mods = mods,
                Links = links,
                Issues = issues,
                Required = required,
                Optional = optional
            };
        }

        /// <summary>Text lines for <c>mods deps</c>, in the same shape as <c>plugins deps</c>.</summary>
        internal static IReadOnlyList<string> DescribeDependencies(string? filter = null)
        {
            SmapiDependencyReport report = Analyze();
            var lines = new List<string>();
            string target = (filter ?? "").Trim();
            bool Matches(string? value) =>
                target.Length == 0 || string.Equals(value, target, StringComparison.OrdinalIgnoreCase);

            lines.Add($"mod 依赖解析：{report.Mods.Count} 个 mod · 必需依赖 {report.Required} · " +
                      $"可选依赖 {report.Optional} · 未满足 {report.Issues.Count}");

            IGrouping<string, SmapiDependencyLink>[] providerRows = report.Links
                .Where(link => link.Satisfied && link.ProviderVersion.Length > 0)
                .Where(link => target.Length == 0 || Matches(link.Target) || Matches(link.Owner) || Matches(link.OwnerId))
                .GroupBy(link => link.Target, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (providerRows.Length > 0)
            {
                lines.Add("  依赖提供方（被依赖 ← 依赖方）：");
                foreach (IGrouping<string, SmapiDependencyLink> group in providerRows)
                {
                    SmapiDependencyLink first = group.First();
                    string dependents = string.Join(" · ", group
                        .Select(link => $"{link.Owner}（{link.Spec}）")
                        .Distinct(StringComparer.OrdinalIgnoreCase));
                    lines.Add($"   {group.Key} v{first.ProviderVersion} ← {dependents}");
                }
            }
            else if (target.Length > 0)
            {
                lines.Add($"  没有与 '{target}' 匹配的已满足依赖。");
            }

            string[] issues = report.Issues
                .Where(issue => target.Length == 0 || issue.Contains(target, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (issues.Length > 0)
            {
                lines.Add("  未满足：");
                foreach (string issue in issues)
                    lines.Add("   ⚠ " + issue);
            }

            SmapiModInfo[] missing = report.Mods
                .Where(mod => !mod.Loaded && !mod.Disabled)
                .Where(mod => target.Length == 0 || Matches(mod.Id) || Matches(mod.Name))
                .ToArray();
            if (missing.Length > 0)
            {
                lines.Add("  加载失败：");
                foreach (SmapiModInfo mod in missing)
                    lines.Add($"   ✖ {mod.Name}（{mod.Id}）：{mod.Error}");
            }

            SmapiModInfo[] disabled = report.Mods
                .Where(mod => mod.Disabled)
                .Where(mod => target.Length == 0 || Matches(mod.Id) || Matches(mod.Name))
                .ToArray();
            if (disabled.Length > 0)
            {
                lines.Add("  已禁用（目录名以 . 开头）：");
                foreach (SmapiModInfo mod in disabled)
                    lines.Add($"   ○ {mod.Name}（{mod.Folder}）");
            }

            return lines;
        }

        /// <summary>Disable a mod by parking it in <c>mods/.trash</c>; enable restores it from there.</summary>
        internal static string SetEnabled(string idOrName, bool enable)
        {
            string root = SmapiModHost.ModsRoot;
            if (string.IsNullOrWhiteSpace(root))
                throw new InvalidOperationException("SMAPI mod 目录未就绪（兼容层未加载成功）。");

            if (!SmapiModMarket.TryBeginMutation(out string mutationError))
                throw new InvalidOperationException(mutationError);
            try
            {
                return SetEnabledCore(root, idOrName, enable);
            }
            finally
            {
                SmapiModMarket.EndMutation();
            }
        }

        private static string SetEnabledCore(string root, string idOrName, bool enable)
        {
            string trashName = SmapiModMarket.TrashFolderName;

            if (!enable)
            {
                SmapiModInfo? info = Snapshot().FirstOrDefault(mod =>
                    string.Equals(mod.Id, idOrName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mod.Name, idOrName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(mod.Folder, idOrName, StringComparison.OrdinalIgnoreCase));
                if (info == null)
                    throw new InvalidOperationException($"没有找到 mod '{idOrName}'。");

                if (info.Folder.StartsWith('.'))
                    return $"{info.Name} 已经是禁用状态。";

                string relative = SmapiModTrash.Move(root, trashName, info.DirectoryPath, "disabled", info.Name, info.Id, null);
                InvalidateSnapshot();
                SmapiModMarket.MarkRestartPending();
                Log.Warn("SMAPI", $"mod '{info.Name}' 已移入回收站（{relative}），重启服务端后不再加载。");
                return $"{info.Name} 已移入回收站（{relative}）；重启服务端后不再加载，可在「回收站」里还原。";
            }

            // Enable: restore from the trash first.
            if (SmapiModTrash.Restore(root, trashName, idOrName, out string restored))
            {
                InvalidateSnapshot();
                SmapiModMarket.MarkRestartPending();
                return restored;
            }

            // Legacy: mods disabled before this change use the ".Name" convention.
            SmapiModInfo? legacy = Snapshot().FirstOrDefault(mod =>
                mod.Folder.StartsWith('.') &&
                (string.Equals(mod.Id, idOrName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(mod.Name, idOrName, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(mod.Folder, idOrName, StringComparison.OrdinalIgnoreCase)));
            if (legacy == null)
                throw new InvalidOperationException($"回收站和已安装列表里都没有找到 '{idOrName}'。");

            string legacySource = Path.Combine(root, legacy.Folder);
            string legacyTarget = Path.Combine(root, legacy.Folder.TrimStart('.'));
            if (Directory.Exists(legacyTarget))
                throw new InvalidOperationException($"目标目录已存在：{Path.GetFileName(legacyTarget)}");

            Directory.Move(legacySource, legacyTarget);
            InvalidateSnapshot();
            SmapiModMarket.MarkRestartPending();
            return $"{legacy.Name} 已启用（{legacy.Folder} -> {Path.GetFileName(legacyTarget)}）；重启服务端后生效。";
        }

        /// <summary>Read the top-level keys of a mod's <c>config.json</c> (read-only view).</summary>
        internal static IReadOnlyList<KeyValuePair<string, string>> ReadConfig(string idOrName)
        {
            SmapiModInfo? info = Snapshot().FirstOrDefault(mod =>
                string.Equals(mod.Id, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mod.Name, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mod.Folder, idOrName, StringComparison.OrdinalIgnoreCase));
            if (info == null)
                throw new InvalidOperationException($"没有找到 mod '{idOrName}'。");

            string configPath = ResolveLiveConfigPath(info);
            if (!File.Exists(configPath))
                return Array.Empty<KeyValuePair<string, string>>();

            var entries = new List<KeyValuePair<string, string>>();
            JsonNode? node = JsonNode.Parse(
                File.ReadAllText(configPath),
                nodeOptions: null,
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (node is JsonObject obj)
            {
                foreach (KeyValuePair<string, JsonNode?> pair in obj)
                    entries.Add(new KeyValuePair<string, string>(pair.Key, pair.Value?.ToJsonString() ?? "null"));
            }

            return entries;
        }

        /// <summary>Resolve config.json through the folder's current name (enable/disable renames it).</summary>
        private static string ResolveLiveConfigPath(SmapiModInfo info)
        {
            string root = SmapiModHost.ModsRoot;
            if (!string.IsNullOrWhiteSpace(root))
            {
                string plainName = info.Folder.TrimStart('.');
                string plain = Path.Combine(root, plainName);
                if (Directory.Exists(plain))
                    return Path.Combine(plain, "config.json");

                string dotted = Path.Combine(root, "." + plainName);
                if (Directory.Exists(dotted))
                    return Path.Combine(dotted, "config.json");
            }

            return info.ConfigPath;
        }

        private static SmapiModDependencyInfo ResolveDependency(IManifestDependency dependency, IReadOnlyDictionary<string, DependencyProvider> providers)
        {
            providers.TryGetValue(dependency.UniqueID, out DependencyProvider? provider);

            string problem;
            if (provider == null)
                problem = "未安装";
            else if (!provider.Loaded)
                problem = provider.Disabled ? "已禁用" : $"加载失败（{provider.Error}）";
            else if (dependency.MinimumVersion != null &&
                     provider.VersionValue != null &&
                     dependency.MinimumVersion.IsNewerThan(provider.VersionValue))
                problem = $"版本过低（需要 {dependency.MinimumVersion}，当前 {provider.Version}）";
            else
                problem = "";

            return new SmapiModDependencyInfo
            {
                UniqueId = dependency.UniqueID,
                MinimumVersion = dependency.MinimumVersion?.ToString() ?? "",
                IsRequired = dependency.IsRequired,
                ProviderVersion = provider?.Version ?? "",
                Satisfied = problem.Length == 0,
                Problem = problem
            };
        }

        /// <summary>Minimal provider facts needed to resolve one dependency edge while building the snapshot.</summary>
        private sealed class DependencyProvider
        {
            public string Version { get; init; } = "";
            public ISemanticVersion? VersionValue { get; init; }
            public bool Loaded { get; init; }
            public bool Disabled { get; init; }
            public string Error { get; init; } = "";
        }
    }
}
