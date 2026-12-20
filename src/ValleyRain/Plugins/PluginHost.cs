#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace ValleyRain
{
    /// <summary>State of a plugin package discovered on disk.</summary>
    public enum PluginStatus
    {
        Loaded,
        Disabled,
        Failed
    }

    /// <summary>One plugin entry reported by the <c>plugins</c> command and the TUI.</summary>
    public sealed class DiscoveredPlugin
    {
        public string Name { get; init; } = "";
        public string Version { get; init; } = "";

        /// <summary>Package stem (<c>ExamplePlugin</c> for <c>ExamplePlugin.vsp</c>).</summary>
        public string DirectoryName { get; init; } = "";

        /// <summary>Same as <see cref="DirectoryName"/>; kept so bundles can show their package.</summary>
        public string PackageName { get; init; } = "";

        /// <summary>Absolute path to the <c>.vsp</c> package.</summary>
        public string SourcePath { get; init; } = "";

        /// <summary>Writable directory for this plugin (<c>plugins/&lt;包&gt;/[插件名]/</c>).</summary>
        public string DataPath { get; init; } = "";

        public PluginStatus Status { get; init; }
        public string? Error { get; init; }
        public PluginManifest? Manifest { get; init; }
        public bool IsBundle { get; init; }
        public IReadOnlyList<string> Permissions { get; init; } = Array.Empty<string>();
        public string? UpdateUrl { get; init; }
        public string? UpdateSha256 { get; init; }
    }

    /// <summary>A plugin instance that was loaded from a package.</summary>
    public sealed class LoadedPlugin
    {
        public string Name { get; init; } = "";
        public string Version { get; init; } = "";
        public string Author { get; init; } = "";

        /// <summary>Package stem this plugin came from.</summary>
        public string DirectoryName { get; init; } = "";

        /// <summary>Absolute path to the source package.</summary>
        public string SourcePath { get; init; } = "";

        public PluginManifest Manifest { get; init; } = new();
        public IValleyPlugin Instance { get; init; } = null!;
        public IReadOnlyList<ServerCommand> Commands => _commands;
        public bool IsBundle { get; init; }

        internal readonly List<ServerCommand> _commands = new();
        internal IPluginContext? Context { get; set; }
        internal PluginEvents? Events { get; set; }
        internal PluginPackageRuntime? Runtime { get; set; }
        internal PluginAccess? Access { get; set; }
        internal IPluginStorage? Storage { get; set; }
        internal IPluginMessaging? Messaging { get; set; }
        internal PluginServices? Services { get; set; }
        internal bool Initialized { get; set; }

        /// <summary>Writable plugin data directory.</summary>
        internal string FolderPath { get; set; } = "";

        public string DataPath => FolderPath;
    }

    /// <summary>
    /// Discovers, loads, unloads and hot-reloads <c>.vsp</c> plugin packages
    /// (ValleyRain 自有格式，ZIP 容器 + plugin.json 清单):
    /// <code>
    /// plugins/
    ///   ExamplePlugin.vsp       plugin.json + ExamplePlugin.dll (+ private deps)
    ///   ExamplePlugin/          writable data: config.json, data/
    /// </code>
    /// One package may declare several plugins (<c>plugins</c> array). They share a single
    /// collectible <see cref="PackageLoadContext"/>, which is reference counted so the load
    /// context is only unloaded after its last plugin is gone. That makes
    /// <c>plugins reload</c> safe for bundles.
    /// </summary>
    internal static class PluginHost
    {
        private static readonly List<LoadedPlugin> _loaded = new();
        private static readonly List<DiscoveredPlugin> _discovered = new();
        private static readonly List<PackageRecord> _records = new();

        public static IReadOnlyList<LoadedPlugin> Loaded => _loaded;
        public static IReadOnlyList<DiscoveredPlugin> Discovered => _discovered;
        public static bool LoadingEnabled { get; private set; } = true;
        public static string RootDirectory { get; private set; } = "";

        // ------------------------------------------------------------------ unload probes

        private sealed class UnloadProbe
        {
            public string Stem = "";
            // Non-generic WeakReference: WeakReference<T>.TryGetTarget writes the target into
            // a stack slot that keeps the context alive across GC.Collect, which would make
            // every package look leaked. IsAlive does not materialize the object.
            public WeakReference? Context;
            public DateTime TrackedAt = DateTime.UtcNow;
            public bool? Leaked;
        }
        private static readonly List<UnloadProbe> _unloadProbes = new();
        private static readonly object _unloadProbeSync = new();
        private static readonly object _slowCommandSync = new();
        private static readonly Dictionary<string, long> _slowCommandAlertMs = new(StringComparer.Ordinal);

        /// <summary>Warns (rate limited) when a plugin command blocks the simulation thread.</summary>
        private static void ReportSlowCommand(string pluginName, string commandName, double elapsedMs, int warnMs)
        {
            string key = pluginName + "|" + commandName;
            long nowMs = Environment.TickCount64;

            lock (_slowCommandSync)
            {
                if (_slowCommandAlertMs.TryGetValue(key, out long lastMs) && nowMs - lastMs < 60_000)
                    return;
                _slowCommandAlertMs[key] = nowMs;
            }

            Log.Warn("Plugins", $"'{pluginName}' 命令 '{commandName}' 耗时 {elapsedMs:F0} ms（阈值 {warnMs} ms）。");
            if (elapsedMs >= warnMs * 10)
                Log.Error("Alert", $"'{pluginName}' 命令 '{commandName}' 阻塞模拟线程 {elapsedMs:F0} ms，请检查插件实现。");
        }

        /// <summary>
        /// Records an unloaded package context and re-checks it after the GC has run, so a
        /// plugin that keeps its load context alive (static events, timers, threads) shows up
        /// in the log and in <c>plugins doctor</c> instead of silently leaking.
        /// </summary>
        internal static void TrackUnloadedContext(string stem, System.Runtime.Loader.AssemblyLoadContext context)
        {
            var probe = new UnloadProbe
            {
                Stem = stem,
                Context = new WeakReference(context)
            };

            lock (_unloadProbeSync)
            {
                _unloadProbes.Add(probe);
                if (_unloadProbes.Count > 64)
                    _unloadProbes.RemoveAt(0);
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(10000).ConfigureAwait(false);
                ProbeContext(probe, final: false);
            });
        }

        /// <summary>
        /// First pass (10s, no forced GC) filters packages that needed a moment to unload
        /// (background tasks, finalizable objects). Only a context still alive after a minute
        /// and a forced collection is reported as leaked.
        /// </summary>
        private static void ProbeContext(UnloadProbe probe, bool final)
        {
            try
            {
                bool alive = probe.Context != null && probe.Context.IsAlive;
                if (alive && !final)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(50000).ConfigureAwait(false);
                        ProbeContext(probe, final: true);
                    });
                    return;
                }

                if (alive)
                {
                    for (int attempt = 0; attempt < 3 && probe.Context != null && probe.Context.IsAlive; attempt++)
                    {
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
                        GC.WaitForPendingFinalizers();
                    }
                    alive = probe.Context != null && probe.Context.IsAlive;
                }

                probe.Leaked = alive;
                if (alive)
                {
                    Log.Warn("Plugins",
                        $"插件包 '{probe.Stem}' 的加载上下文（ALC）在卸载 60 秒后仍被引用，可能存在卸载泄漏（静态事件/后台线程未释放）。");
                }
                else
                {
                    Log.Debug("Plugins", $"插件包 '{probe.Stem}' 的加载上下文已成功回收。");
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Plugins", $"Unload probe for '{probe.Stem}' failed: {ex.Message}");
            }
        }

        /// <summary>Summary used by <c>plugins doctor</c>.</summary>
        internal static (int Pending, int Leaked, IReadOnlyList<string> Names) GetUnloadProbeSummary()
        {
            lock (_unloadProbeSync)
            {
                int pending = _unloadProbes.Count(probe => probe.Leaked == null);
                string[] leaked = _unloadProbes
                    .Where(probe => probe.Leaked == true)
                    .Select(probe => probe.Stem)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                return (pending, leaked.Length, leaked);
            }
        }

        private sealed class EntryRecord
        {
            public string Name = "";
            public string Version = "";
            public PluginManifest Manifest = new();
            public bool ManifestDisabled;
            public string? DisabledReason;

            /// <summary>同名插件由其他包提供时，本入口不加载的原因。</summary>
            public string? ShadowedReason;
        }

        private sealed class PackageRecord
        {
            public string JarPath = "";
            public string FileName = "";
            public string Stem = "";
            public PluginManifest Manifest = new();
            public List<EntryRecord> Entries = new();
            public bool IsDirectory;
            public bool Disabled;
            public string? DisabledReason;
            public bool Failed;
            public string? Failure;

            /// <summary>Required dependency cycle that involves this package, if any.</summary>
            public string? DependencyCycle;

            /// <summary>Readable reason a dependency could not be satisfied (missing, disabled or version).</summary>
            public string? DependencyProblem;

            public IEnumerable<string> Dependencies =>
                Entries.SelectMany(entry => entry.Manifest.Dependencies)
                    .Concat(Manifest.Dependencies)
                    .Distinct(StringComparer.OrdinalIgnoreCase);

            public IEnumerable<string> SoftDependencies =>
                Entries.SelectMany(entry => entry.Manifest.SoftDependencies)
                    .Concat(Manifest.SoftDependencies)
                    .Distinct(StringComparer.OrdinalIgnoreCase);

            public IEnumerable<string> LoadBefore =>
                Entries.SelectMany(entry => entry.Manifest.LoadBefore)
                    .Concat(Manifest.LoadBefore)
                    .Distinct(StringComparer.OrdinalIgnoreCase);

            public IEnumerable<string> LoadAfter =>
                Entries.SelectMany(entry => entry.Manifest.LoadAfter)
                    .Concat(Manifest.LoadAfter)
                    .Distinct(StringComparer.OrdinalIgnoreCase);

            /// <summary>Names this package exports (stem + every entry name).</summary>
            public IEnumerable<string> ExportedNames =>
                new[] { Stem }.Concat(Entries.Select(entry => entry.Name))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>同名插件的提供方选择结果（供 plugins deps / doctor / WebUI 展示）。</summary>
        internal sealed class ProviderChoice
        {
            public string Name { get; init; } = "";
            public string Package { get; init; } = "";
            public string Version { get; init; } = "";
            public string Reason { get; init; } = "";
            public IReadOnlyList<string> Ignored { get; init; } = Array.Empty<string>();
        }

        /// <summary>
        /// 同名插件由多个包提供时自动挑选提供方：优先满足硬依赖的版本约束，其次版本更高，
        /// 最后按包名字典序保证结果稳定。落选的入口只会被标记（不加载），同一包里的
        /// 其他入口仍可正常加载。
        /// </summary>
        private static Dictionary<string, ProviderChoice> SelectProviders(
            IReadOnlyList<PackageRecord> records, bool log = false)
        {
            var demands = new Dictionary<string, List<PluginDependency>>(StringComparer.OrdinalIgnoreCase);
            foreach (PackageRecord record in records)
            {
                if (record.Disabled)
                    continue;
                foreach (EntryRecord entry in record.Entries)
                {
                    entry.ShadowedReason = null;
                    if (entry.DisabledReason != null)
                        continue;

                    foreach (string spec in entry.Manifest.Dependencies)
                    {
                        PluginDependency dependency = PluginDependency.Parse(spec);
                        if (string.IsNullOrWhiteSpace(dependency.Name))
                            continue;
                        if (!demands.TryGetValue(dependency.Name, out List<PluginDependency>? list))
                            demands[dependency.Name] = list = new List<PluginDependency>();
                        list.Add(dependency);
                    }
                }
            }

            var candidates = new Dictionary<string, List<(PackageRecord Record, EntryRecord Entry, string Version, bool Alias)>>(
                StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string name, PackageRecord record, EntryRecord entry, string version, bool alias)
            {
                if (string.IsNullOrWhiteSpace(name))
                    return;
                if (!candidates.TryGetValue(name, out List<(PackageRecord, EntryRecord, string, bool)>? list))
                    candidates[name] = list = new List<(PackageRecord, EntryRecord, string, bool)>();
                list.Add((record, entry, version, alias));
            }

            foreach (PackageRecord record in records)
            {
                if (record.Disabled)
                    continue;

                foreach (EntryRecord entry in record.Entries)
                {
                    if (entry.DisabledReason == null)
                        AddCandidate(entry.Name, record, entry, entry.Version, alias: false);
                }

                // 旧行为允许按包名（stem）引用插件，这里保留为别名候选，但不参与落选屏蔽。
                EntryRecord? primary = record.Entries.FirstOrDefault(entry => entry.DisabledReason == null);
                if (primary != null && !string.Equals(record.Stem, primary.Name, StringComparison.OrdinalIgnoreCase))
                    AddCandidate(record.Stem, record, primary, primary.Version, alias: true);
            }

            var choices = new Dictionary<string, ProviderChoice>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, List<(PackageRecord Record, EntryRecord Entry, string Version, bool Alias)>> pair in candidates)
            {
                List<PluginDependency> specs = demands.TryGetValue(pair.Key, out List<PluginDependency>? demandList)
                    ? demandList
                    : new List<PluginDependency>();

                List<(PackageRecord Record, EntryRecord Entry, string Version, bool Alias)> ordered = pair.Value
                    .OrderByDescending(candidate => specs.Count(spec => spec.IsVersionSatisfied(candidate.Version)))
                    .ThenByDescending(candidate => candidate.Version, Comparer<string>.Create(PluginVersion.Compare))
                    .ThenBy(candidate => candidate.Record.Stem, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(candidate => candidate.Entry.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                (PackageRecord Record, EntryRecord Entry, string Version, bool Alias) winner = ordered[0];
                int satisfied = specs.Count(spec => spec.IsVersionSatisfied(winner.Version));
                string reason;
                if (specs.Count == 0)
                {
                    bool sameVersion = ordered.All(candidate =>
                        PluginVersion.Compare(candidate.Version, winner.Version) == 0);
                    reason = sameVersion ? "版本相同，按包名排序" : "选择最高版本";
                }
                else if (satisfied == specs.Count)
                {
                    reason = $"满足全部 {specs.Count} 个版本约束";
                }
                else if (satisfied > 0)
                {
                    reason = $"满足 {satisfied}/{specs.Count} 个版本约束";
                }
                else
                {
                    reason = $"没有候选满足全部 {specs.Count} 个版本约束，选择版本最高者";
                }

                string[] ignored = ordered.Skip(1)
                    .Select(candidate => $"{candidate.Record.Stem}(v{candidate.Version}" +
                                         (candidate.Alias ? " 按包名" : "") + ")")
                    .ToArray();

                choices[pair.Key] = new ProviderChoice
                {
                    Name = pair.Key,
                    Package = winner.Record.Stem,
                    Version = winner.Version,
                    Reason = reason,
                    Ignored = ignored
                };

                foreach ((PackageRecord Record, EntryRecord Entry, string _, bool Alias) loser in ordered.Skip(1))
                {
                    if (loser.Alias ||
                        !string.Equals(loser.Entry.Name, pair.Key, StringComparison.OrdinalIgnoreCase) ||
                        loser.Entry.ShadowedReason != null)
                    {
                        continue;
                    }

                    loser.Entry.ShadowedReason =
                        $"同名插件 '{pair.Key}' 由包 '{winner.Record.Stem}'（v{winner.Version}）提供，已忽略";
                }

                if (log && ignored.Length > 0)
                {
                    Log.Info("Plugins", $"同名插件 '{pair.Key}'：使用 {winner.Record.Stem} v{winner.Version}" +
                                        $"（{reason}），忽略 {string.Join("、", ignored)}。");
                }
            }

            return choices;
        }

        /// <summary>当前提供方选择结果（只读，不写日志；供依赖面板使用）。</summary>
        internal static IReadOnlyList<ProviderChoice> GetProviderChoices() =>
            SelectProviders(_records)
                .Values
                .OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        // ------------------------------------------------------------------ install

        /// <summary>
        /// Copies a plugin package (<c>.zip</c> or <c>.vsp</c>) into the plugin root.
        /// Returns null on success and reports the installed package stem.
        /// </summary>
        public static string? Install(ServerConfig config, string packagePath, bool overwrite, out string? stem)
        {
            stem = null;
            if (!File.Exists(packagePath))
                return $"找不到插件包：{packagePath}";

            string root = RootDirectory.Length > 0 ? RootDirectory : config.Plugins.ResolvePluginsRoot();
            try
            {
                Directory.CreateDirectory(root);
            }
            catch (Exception ex)
            {
                return $"无法创建插件目录 {root}：{ex.Message}";
            }

            PluginManifest manifest = PluginPackage.ReadManifest(packagePath, Path.GetFileNameWithoutExtension(packagePath));
            string name = PluginPackage.SanitizeFolderName(
                string.IsNullOrWhiteSpace(manifest.Name)
                    ? Path.GetFileNameWithoutExtension(packagePath)
                    : manifest.Name);
            if (string.IsNullOrWhiteSpace(name))
                return "插件包文件名无效。";

            string target = Path.Combine(root, name + ".vsp");
            if (File.Exists(target) && !overwrite)
                return $"插件包已存在：{target}；使用 plugins update 覆盖，或先执行 plugins delete {name} confirm。";

            try
            {
                File.Copy(packagePath, target, overwrite: true);
            }
            catch (Exception ex)
            {
                return $"复制插件包失败：{ex.Message}";
            }

            stem = name;
            PluginPackageWatcher.Suppress(name);
            Log.Info("Plugins", $"Installed plugin package '{name}' from {packagePath}.");
            return null;
        }

        /// <summary>
        /// Overwrites an existing package file (used by <c>plugins update</c>). The previous
        /// package is copied to <c>&lt;包&gt;.vsp.bak</c> so a failed load can roll back.
        /// </summary>
        public static string? ReplacePackage(ServerConfig config, string stem, string packagePath, out string? backupPath)
        {
            backupPath = null;
            string root = RootDirectory.Length > 0 ? RootDirectory : config.Plugins.ResolvePluginsRoot();
            string target = Path.Combine(root, stem + ".vsp");
            try
            {
                if (File.Exists(target))
                {
                    backupPath = target + ".bak";
                    File.Copy(target, backupPath, overwrite: true);
                    ArchiveCurrentPackage(root, stem, target);
                }

                File.Copy(packagePath, target, overwrite: true);
                PluginPackageWatcher.Suppress(stem);
                Log.Info("Plugins", $"Replaced package '{stem}' with {packagePath}.");
                return null;
            }
            catch (Exception ex)
            {
                if (backupPath != null && !File.Exists(target))
                {
                    try { File.Copy(backupPath, target, overwrite: true); } catch { }
                }
                return $"替换插件包失败：{ex.Message}";
            }
        }

        /// <summary>Restores a package saved by <see cref="ReplacePackage"/>.</summary>
        public static bool RestorePackage(string stem, string? backupPath)
        {
            if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
                return false;

            string root = RootDirectory.Length > 0 ? RootDirectory : ServerConfig.Current.Plugins.ResolvePluginsRoot();
            string target = Path.Combine(root, stem + ".vsp");
            try
            {
                File.Copy(backupPath, target, overwrite: true);
                PluginPackageWatcher.Suppress(stem);
                Log.Warn("Plugins", $"Restored previous package '{stem}' after a failed update.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Plugins", $"Could not restore package '{stem}': {ex.Message}");
                return false;
            }
        }

        // ------------------------------------------------------------------ package history / rollback

        private const int MaxPackageHistoryPerPlugin = 5;

        /// <summary>One archived package version kept under <c>plugins/.history/&lt;stem&gt;</c>.</summary>
        public sealed record PackageHistoryEntry(
            int Index,
            string FileName,
            string FullPath,
            string Version,
            DateTime CreatedLocal);

        private static string HistoryRoot(string root) => Path.Combine(root, ".history");

        private static string HistoryDirectory(string root, string stem) =>
            Path.Combine(HistoryRoot(root), stem);

        /// <summary>Archives the package being replaced so <c>plugins rollback</c> can restore it.</summary>
        private static void ArchiveCurrentPackage(string root, string stem, string currentPackage)
        {
            try
            {
                string directory = HistoryDirectory(root, stem);
                Directory.CreateDirectory(directory);

                string version = "unknown";
                try { version = PluginPackage.ReadManifest(currentPackage, stem).Version; }
                catch { }

                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string archive = Path.Combine(directory, $"{stem}-v{SafeVersionTag(version)}-{stamp}.vsp");
                File.Copy(currentPackage, archive, overwrite: true);

                foreach (FileInfo stale in new DirectoryInfo(directory).GetFiles("*.vsp")
                             .OrderByDescending(file => file.LastWriteTimeUtc)
                             .Skip(MaxPackageHistoryPerPlugin))
                {
                    try { stale.Delete(); } catch { }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Plugins", $"无法归档插件历史版本 '{stem}'：{ex.Message}");
            }
        }

        private static string SafeVersionTag(string version)
        {
            var builder = new System.Text.StringBuilder();
            foreach (char c in version ?? "")
                builder.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
            return builder.Length == 0 ? "unknown" : builder.ToString();
        }

        /// <summary>Newest-first list of archived package versions for one plugin.</summary>
        public static IReadOnlyList<PackageHistoryEntry> ListPackageHistory(string stem)
        {
            string safeStem = PluginPackage.SanitizeFolderName(stem);
            if (string.IsNullOrWhiteSpace(safeStem))
                return Array.Empty<PackageHistoryEntry>();

            string root = RootDirectory.Length > 0 ? RootDirectory : ServerConfig.Current.Plugins.ResolvePluginsRoot();
            string directory = HistoryDirectory(root, safeStem);
            if (!Directory.Exists(directory))
                return Array.Empty<PackageHistoryEntry>();

            FileInfo[] files = new DirectoryInfo(directory).GetFiles("*.vsp")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var entries = new List<PackageHistoryEntry>(files.Length);
            for (int i = 0; i < files.Length; i++)
            {
                FileInfo file = files[i];
                entries.Add(new PackageHistoryEntry(
                    i + 1,
                    file.Name,
                    file.FullName,
                    ExtractVersionFromHistoryName(file.Name),
                    file.LastWriteTime));
            }
            return entries;
        }

        private static string ExtractVersionFromHistoryName(string fileName)
        {
            // <stem>-v<version>-<yyyyMMdd-HHmmss>.vsp
            string name = Path.GetFileNameWithoutExtension(fileName);
            int marker = name.LastIndexOf("-v", StringComparison.OrdinalIgnoreCase);
            if (marker < 0)
                return "unknown";

            string tail = name[(marker + 2)..];

            // Strip the trailing "-yyyyMMdd-HHmmss" stamp (16 chars).
            const int stampLength = 16;
            if (tail.Length > stampLength &&
                tail[^stampLength] == '-' &&
                tail[^7] == '-' &&
                tail[^(stampLength - 1)..^7].All(char.IsDigit) &&
                tail[^6..].All(char.IsDigit))
            {
                tail = tail[..^stampLength];
            }

            return tail.Length == 0 ? "unknown" : tail;
        }

        /// <summary>
        /// Restores an archived package version. <paramref name="selector"/> accepts an empty value
        /// (newest), <c>#2</c>/<c>2</c> (1-based index) or a version/file-name fragment.
        /// Returns the stem on success, otherwise null with <paramref name="message"/> set.
        /// </summary>
        public static string? RollbackPackage(string stem, string? selector, out string message)
        {
            string safeStem = PluginPackage.SanitizeFolderName(stem);
            if (string.IsNullOrWhiteSpace(safeStem))
            {
                message = "插件名无效。";
                return null;
            }

            IReadOnlyList<PackageHistoryEntry> history = ListPackageHistory(safeStem);
            if (history.Count == 0)
            {
                message = $"'{safeStem}' 没有可回滚的历史版本。";
                return null;
            }

            string clean = (selector ?? "").Trim().TrimStart('#');
            PackageHistoryEntry? target;
            if (clean.Length == 0)
            {
                target = history[0];
            }
            else if (int.TryParse(clean, out int index))
            {
                target = index >= 1 && index <= history.Count ? history[index - 1] : null;
            }
            else
            {
                target = history.FirstOrDefault(entry =>
                    entry.Version.Contains(clean, StringComparison.OrdinalIgnoreCase) ||
                    entry.FileName.Contains(clean, StringComparison.OrdinalIgnoreCase));
            }

            if (target == null)
            {
                message = $"没有匹配 '{selector}' 的历史版本（可用 plugins history {safeStem} 查看）。";
                return null;
            }

            string root = RootDirectory.Length > 0 ? RootDirectory : ServerConfig.Current.Plugins.ResolvePluginsRoot();
            string current = Path.Combine(root, safeStem + ".vsp");
            try
            {
                File.Copy(target.FullPath, current, overwrite: true);
                PluginPackageWatcher.Suppress(safeStem);
                message = $"已把 '{safeStem}' 回滚到 v{target.Version}（{target.FileName}）。";
                Log.Warn("Plugins", message);
                return safeStem;
            }
            catch (Exception ex)
            {
                message = $"回滚失败：{ex.Message}";
                return null;
            }
        }

        // ------------------------------------------------------------------ discovery
        /// <summary>
        /// Applies <see cref="IPluginDataPatcher"/> hooks after the game data catalogs load and
        /// before the world is created, so edits affect initial NPC/crop/item/building creation.
        /// </summary>
        public static void ApplyDataPatches() => PluginDataPatcher.ApplyAll();

        public static void LoadAll(ServerConfig config)
        {
            _loaded.Clear();
            _discovered.Clear();
            _records.Clear();
            LoadingEnabled = config.Plugins.Enabled;
            RootDirectory = config.Plugins.ResolvePluginsRoot();
            PluginProfiler.Configure(config.Plugins.Profiling, config.Plugins.SlowOperationMs,
                config.Plugins.SlowAlertEnabled, config.Plugins.SlowAlertCount, config.Plugins.SlowAlertWindowSeconds,
                config.Plugins.ResourceQuotaEnabled, config.Plugins.CpuQuotaMsPerSecond,
                config.Plugins.AllocationQuotaMbPerMinute, config.Plugins.QuotaWindowSeconds,
                config.Plugins.QuotaConsecutiveWindows, config.Plugins.QuotaAutoDisable);

            // Claims and container locks describe physical world protection, so every plugin
            // reads and writes the same shared store instead of a private per-plugin copy.
            string sharedData = Path.Combine(RootDirectory, ".shared");
            PluginClaimService.ConfigureSharedStore(sharedData);
            PluginContainerLockService.ConfigureSharedStore(sharedData);

            if (!config.Plugins.Enabled)
            {
                Log.Info("Plugins", "Plugin loading is disabled in config.json.");
                return;
            }

            try
            {
                Directory.CreateDirectory(RootDirectory);
            }
            catch (Exception ex)
            {
                Log.Warn("Plugins", $"Could not create plugins directory {RootDirectory}: {ex.Message}");
                return;
            }

            // 跨插件契约：.shared 里的 DLL 只载入一次（不可回收上下文），这样两个插件包
            // 引用同一份契约时类型标识一致，类型化服务才能互通。
            SharedContractHost.Configure(RootDirectory);

            if (config.Plugins.AutoReload)
                PluginPackageWatcher.Start();

            var packages = new List<string>();
            try
            {
                packages.AddRange(Directory.GetFiles(RootDirectory, "*" + PluginPackage.Extension, SearchOption.TopDirectoryOnly));

                if (config.Plugins.DevelopmentMode)
                {
                    foreach (string folder in Directory.GetDirectories(RootDirectory))
                    {
                        if (!PluginPackage.IsDevelopmentPackage(folder))
                            continue;

                        string devStem = Path.GetFileName(folder);
                        // A development folder shadows a .vsp with the same stem so DLL builds
                        // can be tested without packing.
                        packages.RemoveAll(path =>
                            string.Equals(Path.GetFileNameWithoutExtension(path), devStem, StringComparison.OrdinalIgnoreCase));
                        packages.Add(folder);
                        Log.Info("Plugins", $"Development package '{devStem}' loaded from folder {folder}.");
                    }
                }

                packages.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Log.Warn("Plugins", $"Could not enumerate {RootDirectory}: {ex.Message}");
                return;
            }

            if (packages.Count == 0)
            {
                Log.Info("Plugins", $"No plugin packages installed in {RootDirectory}.");
                return;
            }

            foreach (string path in packages)
                _records.Add(CreateRecord(path, config));

            foreach (PackageRecord record in SolveLoadOrder(_records))
            {
                if (record.Disabled)
                {
                    Log.Info("Plugins", $"Skipped disabled package '{record.Stem}' ({record.DisabledReason}).");
                    continue;
                }
                if (record.Failed)
                {
                    Log.Error("Plugins", $"{record.Stem}: {record.Failure}");
                    continue;
                }
                if (record.Entries.Count > 0 &&
                    record.Entries.All(entry => entry.ShadowedReason != null || entry.DisabledReason != null))
                {
                    string reason = record.Entries[0].ShadowedReason ?? record.Entries[0].DisabledReason ?? "无启用入口";
                    Log.Info("Plugins", $"Skipped package '{record.Stem}'：{reason}。");
                    continue;
                }

                PreparedLoad prepared = Prepare(record, config);
                if (prepared.Error != null)
                {
                    record.Failed = true;
                    record.Failure = prepared.Error;
                    Discard(prepared);
                    Log.Error("Plugins", $"{record.Stem}: {record.Failure}");
                    continue;
                }

                Commit(record, prepared, startNow: false);
            }

            RefreshRows();
            LogSummary();
        }

        private static PackageRecord CreateRecord(string packagePath, ServerConfig config)
        {
            bool isDirectory = Directory.Exists(packagePath);
            string fileName = Path.GetFileName(packagePath);
            string stem = Path.GetFileNameWithoutExtension(packagePath);
            if (isDirectory)
                stem = Path.GetFileName(packagePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? stem;

            PluginManifest manifest = isDirectory
                ? PluginManifest.Load(packagePath, stem)
                : PluginPackage.ReadManifest(packagePath, stem);
            var record = new PackageRecord
            {
                JarPath = packagePath,
                FileName = fileName,
                Stem = stem,
                Manifest = manifest,
                IsDirectory = isDirectory
            };

            if (manifest.IsBundle)
            {
                foreach (PluginManifest.PluginEntry entry in manifest.Plugins)
                {
                    PluginManifest effective = manifest.ForEntry(entry);
                    record.Entries.Add(new EntryRecord
                    {
                        Name = effective.Name,
                        Version = effective.Version,
                        Manifest = effective,
                        ManifestDisabled = !entry.Enabled
                    });
                }
            }
            else
            {
                record.Entries.Add(new EntryRecord
                {
                    Name = string.IsNullOrWhiteSpace(manifest.Name) ? stem : manifest.Name,
                    Version = manifest.Version,
                    Manifest = manifest
                });
            }

            ApplyDisabledState(record, config);
            return record;
        }

        private static void ApplyDisabledState(PackageRecord record, ServerConfig config)
        {
            string marker = record.IsDirectory
                ? Path.Combine(record.JarPath, ".disabled")
                : record.JarPath + ".disabled";
            bool markerExists = File.Exists(marker);
            bool packageDisabled =
                config.Plugins.IsDisabled(record.Stem) ||
                config.Plugins.IsDisabled(record.FileName) ||
                markerExists;

            record.Disabled = packageDisabled;
            record.DisabledReason = markerExists
                ? ".disabled 标记文件"
                : packageDisabled ? "config.json Plugins.Disabled" : null;

            foreach (EntryRecord entry in record.Entries)
            {
                if (packageDisabled)
                    entry.DisabledReason = record.DisabledReason;
                else if (entry.ManifestDisabled)
                    entry.DisabledReason = "plugin.json 中标记为禁用";
                else
                    entry.DisabledReason = config.Plugins.IsDisabled(entry.Name)
                        ? "config.json Plugins.Disabled"
                        : null;
            }
        }

        /// <summary>
        /// Topological order over hard/soft dependencies and LoadBefore/LoadAfter. With
        /// <paramref name="reportFailures"/> the solver marks packages failed (and logs);
        /// without it the order is produced silently, which <see cref="ReloadAll"/> uses.
        /// </summary>
        private static List<PackageRecord> SolveLoadOrder(List<PackageRecord> records, bool reportFailures = true)
        {
            Dictionary<string, ProviderChoice> choices = SelectProviders(records, log: reportFailures);

            var byName = new Dictionary<string, PackageRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (PackageRecord record in records)
            {
                AddName(record.Stem, record);
                foreach (EntryRecord entry in record.Entries)
                    AddName(entry.Name, record);
            }

            void AddName(string name, PackageRecord record)
            {
                if (string.IsNullOrWhiteSpace(name))
                    return;
                // 同名插件已选定提供方：落选包不再注册该名字，避免抢占依赖解析。
                if (choices.TryGetValue(name, out ProviderChoice? choice) &&
                    !string.Equals(choice.Package, record.Stem, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                byName.TryAdd(name, record);
            }

            var prerequisites = new Dictionary<PackageRecord, List<(PackageRecord Record, bool Required, string Reason)>>();

            void AddPrerequisite(PackageRecord record, PackageRecord dep, bool required, string reason)
            {
                if (ReferenceEquals(record, dep))
                    return;
                if (!prerequisites.TryGetValue(record, out List<(PackageRecord, bool, string)>? list))
                    prerequisites[record] = list = new();
                if (!list.Any(item => ReferenceEquals(item.Item1, dep)))
                    list.Add((dep, required, reason));
            }

            void AddPrerequisiteByName(PackageRecord record, string spec, bool required, string label)
            {
                string name = PluginDependency.Parse(spec).Name;
                if (string.IsNullOrWhiteSpace(name))
                    return;
                if (byName.TryGetValue(name, out PackageRecord? dep))
                    AddPrerequisite(record, dep, required, $"{label} '{spec}'");
            }

            foreach (PackageRecord record in records)
            {
                // Hard dependencies: load first and fail this package when they cannot load.
                foreach (string dependency in record.Dependencies)
                    AddPrerequisiteByName(record, dependency, required: true, "依赖");

                // Soft dependencies and LoadAfter only affect ordering.
                foreach (string dependency in record.SoftDependencies)
                    AddPrerequisiteByName(record, dependency, required: false, "软依赖");
                foreach (string dependency in record.LoadAfter)
                    AddPrerequisiteByName(record, dependency, required: false, "LoadAfter");

                // LoadBefore means "the named plugin loads after me".
                foreach (string name in record.LoadBefore)
                {
                    string target = PluginDependency.Parse(name).Name;
                    if (string.IsNullOrWhiteSpace(target))
                        continue;
                    if (byName.TryGetValue(target, out PackageRecord? other))
                        AddPrerequisite(other, record, required: false, $"LoadBefore '{name}'");
                }
            }

            var ordered = new List<PackageRecord>();
            var visited = new HashSet<PackageRecord>();
            var visiting = new HashSet<PackageRecord>();

            bool Visit(PackageRecord record, List<string> chain, bool requiredEdge)
            {
                if (visited.Contains(record))
                    return !record.Failed;

                if (!visiting.Add(record))
                {
                    string cycle = string.Join(" -> ", chain.Append(record.Stem));
                    if (requiredEdge)
                    {
                        if (reportFailures)
                        {
                            record.Failed = true;
                            record.Failure ??= $"循环依赖：{cycle}";
                            record.DependencyCycle ??= cycle;
                            Log.Error("Plugins", $"{record.Stem}: {record.Failure}");
                        }
                        return false;
                    }

                    if (reportFailures)
                        Log.Warn("Plugins", $"{record.Stem}: 忽略软依赖/顺序约束造成的循环：{cycle}");
                    return true;
                }

                bool usable = true;
                if (prerequisites.TryGetValue(record, out List<(PackageRecord Record, bool Required, string Reason)>? deps))
                {
                    foreach ((PackageRecord dep, bool required, string reason) in deps)
                    {
                        bool depUsable = Visit(dep, chain.Append(record.Stem).ToList(), required);
                        if (depUsable)
                            continue;

                        if (required)
                        {
                            if (reportFailures)
                            {
                                record.Failed = true;
                                record.Failure ??= $"{reason} 无法加载";
                                record.DependencyProblem ??= record.Failure;
                            }
                            usable = false;
                        }
                        else if (reportFailures)
                        {
                            Log.Warn("Plugins", $"{record.Stem}: {reason} 未就绪，已忽略该顺序约束。");
                        }
                    }
                }

                visiting.Remove(record);
                visited.Add(record);
                ordered.Add(record);
                return usable;
            }

            foreach (PackageRecord record in records)
            {
                if (record.Disabled)
                    continue;
                Visit(record, new List<string>(), requiredEdge: true);
            }

            ordered.AddRange(records.Where(record => !ordered.Contains(record)));
            return ordered;
        }

        /// <summary>
        /// Finds the package declaring <paramref name="pluginName"/> (or using it as stem) so a
        /// failed dependency check can say whether it is missing, disabled or broken.
        /// </summary>
        private static PackageRecord? FindProvider(PackageRecord self, string pluginName)
        {
            List<PackageRecord> candidates = _records
                .Where(candidate =>
                    !ReferenceEquals(candidate, self) &&
                    !string.Equals(candidate.Stem, self.Stem, StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(candidate.Stem, pluginName, StringComparison.OrdinalIgnoreCase) ||
                     candidate.Entries.Any(entry => string.Equals(entry.Name, pluginName, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            if (candidates.Count == 0)
                return null;

            // 同名插件可能由多个包提供：优先报告实际选中的提供方，其次报告未落选的那个。
            ProviderChoice? choice = GetProviderChoices()
                .FirstOrDefault(candidate => string.Equals(candidate.Name, pluginName, StringComparison.OrdinalIgnoreCase));
            if (choice != null)
            {
                PackageRecord? selected = candidates.FirstOrDefault(candidate =>
                    string.Equals(candidate.Stem, choice.Package, StringComparison.OrdinalIgnoreCase));
                if (selected != null)
                    return selected;
            }

            return candidates.FirstOrDefault(candidate =>
                       candidate.Entries.Any(entry =>
                           string.Equals(entry.Name, pluginName, StringComparison.OrdinalIgnoreCase) &&
                           entry.ShadowedReason == null)) ??
                   candidates[0];
        }

        private sealed class PreparedLoad
        {
            public List<LoadedPlugin> Plugins = new();
            public PluginPackageRuntime? Runtime;
            public string? Error;
        }

        /// <summary>
        /// Validates a package and creates its plugin instances in a fresh collectible load
        /// context without touching the running plugin list. A failed prepare leaves the
        /// currently loaded version untouched.
        /// </summary>
        private static PreparedLoad Prepare(PackageRecord record, ServerConfig config)
        {
            var prepared = new PreparedLoad();

            if (!PluginApiVersion.IsCompatible(record.Manifest.ApiVersion))
            {
                prepared.Error = $"需要插件 API <= {PluginApiVersion.Current}（清单声明 {record.Manifest.ApiVersion}）";
                return prepared;
            }

            if (PluginApiVersion.IsDeprecated(record.Manifest.ApiVersion))
            {
                Log.Warn("Plugins",
                    $"{record.Stem}: 清单声明的插件 API {record.Manifest.ApiVersion} 已过时（当前 {PluginApiVersion.Current}），建议升级插件。");
            }

            if (!PluginVersion.IsAtLeast(Banner.Version, record.Manifest.MinimumServerVersion))
            {
                prepared.Error = $"需要服务端版本 >= {record.Manifest.MinimumServerVersion}（当前 {Banner.Version}）";
                return prepared;
            }

            if (record.IsDirectory)
            {
                Log.Debug("Plugins", $"{record.Stem}: 开发目录包，跳过 SHA-256 校验。");
            }
            else if (!PluginTrust.IsTrusted(record.JarPath, out string packageHash, out string? trustError))
            {
                prepared.Error = trustError;
                return prepared;
            }
            else
            {
                Log.Debug("Plugins", $"{record.Stem}: SHA-256={packageHash}");
            }

            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (EntryRecord entry in record.Entries)
            {
                if (entry.DisabledReason != null || entry.ShadowedReason != null)
                    skip.Add(entry.Name);
            }

            // Static pre-checks must run before LoadAll so a rejected package never executes
            // plugin constructors / static initializers (untrusted code).
            var preAvailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (EntryRecord entry in record.Entries)
            {
                if (entry.DisabledReason != null || entry.ShadowedReason != null)
                    continue;
                if (!string.IsNullOrWhiteSpace(entry.Name))
                    preAvailable[entry.Name] = entry.Version;
            }
            foreach (LoadedPlugin loaded in _loaded)
            {
                if (string.Equals(loaded.DirectoryName, record.Stem, StringComparison.OrdinalIgnoreCase))
                    continue;
                preAvailable.TryAdd(loaded.Name, loaded.Version);
            }

            if (config.Plugins.RequireExplicitPermissions)
            {
                foreach (EntryRecord entry in record.Entries)
                {
                    if (entry.DisabledReason != null || entry.ShadowedReason != null)
                        continue;
                    if (!PluginPermissions.IsExplicit(entry.Manifest.Permissions))
                    {
                        prepared.Error = $"插件 '{entry.Name}' 未声明 permissions，而 Plugins.RequireExplicitPermissions 已开启。";
                        return prepared;
                    }
                }
            }

            foreach (EntryRecord entry in record.Entries)
            {
                if (entry.DisabledReason != null || entry.ShadowedReason != null)
                    continue;
                foreach (string dependency in entry.Manifest.Dependencies)
                {
                    PluginDependency parsed = PluginDependency.Parse(dependency);
                    if (string.IsNullOrWhiteSpace(parsed.Name))
                        continue;
                    if (!preAvailable.TryGetValue(parsed.Name, out string? availableVersion))
                    {
                        PackageRecord? owner = FindProvider(record, parsed.Name);
                        string detail = owner switch
                        {
                            null => $"缺少依赖 {parsed.Describe()}：请先安装提供该插件的包",
                            { Disabled: true } => $"依赖 {parsed.Describe()} 由插件包 '{owner.Stem}' 提供，但该包已禁用，请先执行 plugins enable {owner.Stem}",
                            { Failed: true } => $"依赖 {parsed.Describe()} 由插件包 '{owner.Stem}' 提供，但该包加载失败" +
                                                 (string.IsNullOrWhiteSpace(owner.Failure) ? "" : $"（{owner.Failure.TrimEnd('。')}）"),
                            _ => $"依赖 {parsed.Describe()} 由插件包 '{owner.Stem}' 提供，但对应插件未加载（检查 Plugins.Disabled 与 plugin.json 的 plugins 数组）"
                        };
                        prepared.Error = $"插件 '{entry.Name}' {detail}。";
                        record.DependencyProblem = prepared.Error;
                        return prepared;
                    }
                    if (!parsed.IsVersionSatisfied(availableVersion))
                    {
                        prepared.Error = $"插件 '{entry.Name}' 依赖 {parsed.Describe()}，但当前版本为 {availableVersion}（版本不满足）。";
                        record.DependencyProblem = prepared.Error;
                        return prepared;
                    }
                }
            }

            string packageData = Path.Combine(RootDirectory, record.Stem);
            string? error;
            PluginPackageRuntime? runtime;
            List<LoadedPlugin> plugins = record.IsDirectory
                ? PluginPackage.LoadAllFromDirectory(
                    record.JarPath, packageData, record.Manifest, skip, out error, out runtime)
                : PluginPackage.LoadAll(
                    record.JarPath, packageData, record.Manifest, skip, out error, out runtime);

            prepared.Plugins = plugins;
            prepared.Runtime = runtime;
            if (error != null)
            {
                prepared.Error = error;
                return prepared;
            }

            // Deja vu: a dependency may live in this same package or in an already loaded one.
            // The previous version of this package is ignored so a stale copy cannot satisfy it.
            var available = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (LoadedPlugin plugin in plugins)
                available[plugin.Name] = plugin.Version;
            foreach (LoadedPlugin plugin in _loaded)
            {
                if (string.Equals(plugin.DirectoryName, record.Stem, StringComparison.OrdinalIgnoreCase))
                    continue;
                available.TryAdd(plugin.Name, plugin.Version);
            }

            foreach (EntryRecord entry in record.Entries)
            {
                if (entry.DisabledReason != null || entry.ShadowedReason != null)
                    continue;

                foreach (string dependency in entry.Manifest.Dependencies)
                {
                    PluginDependency parsed = PluginDependency.Parse(dependency);
                    if (string.IsNullOrWhiteSpace(parsed.Name))
                        continue;

                    if (!available.TryGetValue(parsed.Name, out string? version))
                    {
                        PackageRecord? owner = FindProvider(record, parsed.Name);
                        string detail = owner switch
                        {
                            null => $"缺少依赖 {parsed.Describe()}：请先安装提供该插件的包",
                            { Disabled: true } => $"依赖 {parsed.Describe()} 由插件包 '{owner.Stem}' 提供，但该包已禁用，请先执行 plugins enable {owner.Stem}",
                            { Failed: true } => $"依赖 {parsed.Describe()} 由插件包 '{owner.Stem}' 提供，但该包加载失败" +
                                                 (string.IsNullOrWhiteSpace(owner.Failure) ? "" : $"（{owner.Failure.TrimEnd('。')}）"),
                            _ => $"依赖 {parsed.Describe()} 由插件包 '{owner.Stem}' 提供，但对应插件未加载（检查 Plugins.Disabled 与 plugin.json 的 plugins 数组）"
                        };
                        prepared.Error = $"插件 '{entry.Name}' {detail}。";
                        record.DependencyProblem = prepared.Error;
                        return prepared;
                    }

                    if (!parsed.IsVersionSatisfied(version))
                    {
                        prepared.Error = $"插件 '{entry.Name}' 依赖 {parsed.Describe()}，但当前版本为 {version}（版本不满足）。";
                        record.DependencyProblem = prepared.Error;
                        return prepared;
                    }
                }
            }

            if (config.Plugins.RequireExplicitPermissions)
            {
                foreach (LoadedPlugin plugin in plugins)
                {
                    if (!PluginPermissions.IsExplicit(plugin.Manifest.Permissions))
                    {
                        prepared.Error = $"插件 '{plugin.Name}' 未声明 permissions，而 Plugins.RequireExplicitPermissions 已开启。";
                        return prepared;
                    }
                }
            }

            return prepared;
        }

        /// <summary>Releases the instances of a rejected prepare (old version keeps running).</summary>
        private static void Discard(PreparedLoad prepared)
        {
            bool hasPlugins = prepared.Plugins.Count > 0;
            foreach (LoadedPlugin plugin in prepared.Plugins.ToArray())
                Unload(plugin, callShutdown: false, clearSharedRuntimeState: false);

            if (!hasPlugins)
                prepared.Runtime?.Release();

            prepared.Plugins.Clear();
            prepared.Runtime = null;
        }

        /// <summary>Publishes a prepared package to the live plugin list and starts it.</summary>
        private static void Commit(PackageRecord record, PreparedLoad prepared, bool startNow)
        {
            foreach (LoadedPlugin plugin in prepared.Plugins)
            {
                plugin.Access = new PluginAccess(plugin.Name, plugin.Manifest.Permissions);
                WarnPermissions(plugin);
                _loaded.Add(plugin);
                ServerEvents.RaisePluginLoaded(new PluginLoadedEventArgs
                {
                    PluginName = plugin.Name,
                    Version = plugin.Version,
                    PackageName = plugin.DirectoryName
                });
                Log.Info("Plugins", $"Loaded {plugin.Name} v{plugin.Version} from {record.FileName}.");
                if (startNow)
                    StartPlugin(plugin);
            }

            prepared.Plugins.Clear();
            prepared.Runtime = null;
        }

        private static void WarnPermissions(LoadedPlugin plugin)
        {
            if (!PluginPermissions.IsExplicit(plugin.Manifest.Permissions))
            {
                Log.Warn("Plugins",
                    $"插件 '{plugin.Name}' 的 plugin.json 未声明 permissions，已按兼容模式授予全部权限；" +
                    "建议补充 permissions（chat/players/world/commands/commands.admin/*）。");
                return;
            }
            PluginPermissions.WarnUnknown(plugin.Name, plugin.Manifest.Permissions);
        }

        private static void RefreshRows()
        {
            _discovered.Clear();
            foreach (PackageRecord record in _records)
            {
                foreach (EntryRecord entry in record.Entries)
                {
                    PluginStatus status;
                    string? error = null;
                    if (record.Disabled)
                    {
                        status = PluginStatus.Disabled;
                        error = record.DisabledReason;
                    }
                    else if (record.Failed)
                    {
                        status = PluginStatus.Failed;
                        error = record.Failure;
                    }
                    else if (entry.ShadowedReason != null)
                    {
                        status = PluginStatus.Disabled;
                        error = entry.ShadowedReason;
                    }
                    else
                    {
                        LoadedPlugin? loaded = FindLoadedExact(entry.Name);
                        if (loaded != null)
                        {
                            status = PluginStatus.Loaded;
                        }
                        else if (entry.DisabledReason != null)
                        {
                            status = PluginStatus.Disabled;
                            error = entry.DisabledReason;
                        }
                        else
                        {
                            status = PluginStatus.Failed;
                            error = record.Failure ?? "未加载（初始化失败或包内缺少入口类型）";
                        }
                    }

                    _discovered.Add(new DiscoveredPlugin
                    {
                        Name = entry.Name,
                        Version = entry.Version,
                        DirectoryName = record.Stem,
                        PackageName = record.Stem,
                        SourcePath = record.JarPath,
                        DataPath = DataDirectoryFor(record, entry.Name),
                        Status = status,
                        Error = error,
                        Manifest = entry.Manifest,
                        IsBundle = record.Manifest.IsBundle,
                        Permissions = entry.Manifest.Permissions,
                        UpdateUrl = entry.Manifest.UpdateUrl,
                        UpdateSha256 = entry.Manifest.UpdateSha256
                    });
                }
            }
        }

        private static string DataDirectoryFor(PackageRecord record, string pluginName) =>
            record.Manifest.IsBundle
                ? Path.Combine(RootDirectory, record.Stem, PluginPackage.SanitizeFolderName(pluginName))
                : Path.Combine(RootDirectory, record.Stem);

        private static LoadedPlugin? FindLoadedExact(string name) =>
            _loaded.FirstOrDefault(plugin => string.Equals(plugin.Name, name, StringComparison.OrdinalIgnoreCase));

        private static void LogSummary()
        {
            int loaded = _discovered.Count(plugin => plugin.Status == PluginStatus.Loaded);
            int disabled = _discovered.Count(plugin => plugin.Status == PluginStatus.Disabled);
            int failed = _discovered.Count(plugin => plugin.Status == PluginStatus.Failed);
            Log.Info("Plugins", $"Discovered {_discovered.Count} plugin(s) in {_discovered.Select(p => p.PackageName).Distinct().Count()} package(s) " +
                $"in {RootDirectory}: {loaded} enabled, {disabled} disabled, {failed} failed.");
        }

        // ------------------------------------------------------------------ lifecycle

        public static void StartAll(int port)
        {
            PluginMetrics.SetAutoDisableHandler((name, reason) =>
                Program.RunOnMainThread(() => AutoDisable(name, reason)));
            PluginProfiler.SetQuotaHandler((name, reason) =>
                Program.RunOnMainThread(() => AutoDisable(name, reason)));

            foreach (LoadedPlugin plugin in _loaded.ToArray())
                StartPlugin(plugin);

            ServerEvents.RaiseSaveLoaded(new SaveLoadedEventArgs
            {
                WorldFolder = SaveManager.ActiveWorldFolder,
                FarmName = ServerConfig.Current.World.FarmName
            });

            ServerEvents.RaiseServerStarted(new ServerStartedEventArgs
            {
                Port = port,
                WorldFolder = SaveManager.ActiveWorldFolder
            });
        }

        private static bool StartPlugin(LoadedPlugin plugin)
        {
            if (plugin.Initialized)
                return true;

            try
            {
                var events = new PluginEvents(plugin.Name);
                var context = new PluginContext(plugin, events);
                plugin.Events = events;
                plugin.Context = context;
                plugin.Storage = context.Storage;
                plugin.Messaging = context.Messaging;
                plugin.Services = context.ServiceRegistry;

                PluginMetrics.Register(plugin.Name);
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    if (plugin.Instance is IPluginLifecycle lifecycle)
                        lifecycle.OnLoad(context);
                    plugin.Instance.Initialize(context);
                    if (plugin.Instance is IPluginLifecycle enabled)
                        enabled.OnEnable();
                    stopwatch.Stop();
                    PluginMetrics.RecordLoad(plugin.Name, stopwatch.Elapsed.TotalMilliseconds);
                }
                catch (Exception initializeError)
                {
                    stopwatch.Stop();
                    PluginMetrics.RecordLoadError(plugin.Name, stopwatch.Elapsed.TotalMilliseconds, initializeError);
                    throw;
                }

                plugin.Initialized = true;
                ServerEvents.RaisePluginEnabled(new PluginEnabledEventArgs
                {
                    PluginName = plugin.Name,
                    Version = plugin.Version,
                    PackageName = plugin.DirectoryName
                });
                Log.Info("Plugins", $"Initialized {plugin.Name} v{plugin.Version}.");
                return true;
            }
            catch (Exception ex)
            {
                plugin.Initialized = false;
                Log.Error("Plugins", $"Plugin '{plugin.Name}' failed to initialize; unloading it", ex);
                Unload(plugin, callShutdown: false);
                PackageRecord? record = _records.FirstOrDefault(r =>
                    string.Equals(r.Stem, plugin.DirectoryName, StringComparison.OrdinalIgnoreCase));
                if (record != null && !record.Failed)
                {
                    record.Failed = true;
                    record.Failure = $"插件 '{plugin.Name}' 初始化失败：{ex.Message}";
                }
                RefreshRows();
                return false;
            }
        }

        private static void Unload(
            LoadedPlugin plugin,
            bool callShutdown,
            string? reason = null,
            bool clearSharedRuntimeState = true)
        {
            if (callShutdown && plugin.Initialized)
            {
                if (plugin.Instance is IPluginLifecycle lifecycle)
                {
                    try { lifecycle.OnDisable(); }
                    catch (Exception ex) { Log.Warn("Plugins", $"Plugin '{plugin.Name}' threw in OnDisable: {ex.Message}"); }
                }

                ServerEvents.RaisePluginDisabled(new PluginDisabledEventArgs
                {
                    PluginName = plugin.Name,
                    Version = plugin.Version,
                    PackageName = plugin.DirectoryName,
                    Reason = reason ?? (callShutdown ? "unload/disable" : "initialize failed")
                });

                try
                {
                    plugin.Instance.Shutdown();
                }
                catch (Exception ex)
                {
                    Log.Warn("Plugins", $"Plugin '{plugin.Name}' threw during shutdown: {ex.Message}");
                }

                if (plugin.Instance is IPluginLifecycle unloaded)
                {
                    try { unloaded.OnUnload(); }
                    catch (Exception ex) { Log.Warn("Plugins", $"Plugin '{plugin.Name}' threw in OnUnload: {ex.Message}"); }
                }
            }

            try { plugin.Storage?.Flush(); } catch { }
            try { (plugin.Messaging as IDisposable)?.Dispose(); } catch { }
            try { plugin.Events?.Dispose(); } catch { }
            try { plugin.Services?.Dispose(); } catch { }
            if (clearSharedRuntimeState)
            {
                PluginScheduler.CancelAll(plugin.Name);
                PluginRateLimiter.Forget(plugin.Name);
                PluginMetrics.Forget(plugin.Name);
            }

            foreach (ServerCommand command in plugin.Commands)
                Program.CommandRegistry.Unregister(command);
            plugin._commands.Clear();

            plugin.Initialized = false;
            try { (plugin.Context as IDisposable)?.Dispose(); } catch { }
            plugin.Events = null;
            plugin.Context = null;
            plugin.Storage = null;
            plugin.Messaging = null;
            plugin.Services = null;
            bool wasLoaded = _loaded.Remove(plugin);
            if (wasLoaded)
            {
                ServerEvents.RaisePluginUnloaded(new PluginUnloadedEventArgs
                {
                    PluginName = plugin.Name,
                    Version = plugin.Version,
                    PackageName = plugin.DirectoryName
                });
            }
            try { ServerEvents.RemoveHandlersFromLoadContext(plugin.Runtime?.Context); } catch { }
            try { plugin.Runtime?.Release(); } catch { }
        }

        /// <summary>Unloads a plugin after its error budget is exhausted; config stays enabled.</summary>
        internal static bool AutoDisable(string pluginName, string reason)
        {
            LoadedPlugin? plugin = _loaded.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, pluginName, StringComparison.OrdinalIgnoreCase));
            if (plugin == null)
                return false;

            Log.Error("Plugins", $"插件 '{pluginName}' 触发错误熔断，已自动禁用：{reason}");
            Unload(plugin, callShutdown: true, reason: "auto-disabled: " + reason);
            return true;
        }

        public static void ShutdownAll()
        {
            PluginPackageWatcher.Stop();
            foreach (LoadedPlugin plugin in _loaded.ToArray())
                Unload(plugin, callShutdown: true);
        }

        // ------------------------------------------------------------------ management

        public static LoadedPlugin? FindLoaded(string name) =>
            _loaded.FirstOrDefault(plugin =>
                string.Equals(plugin.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(plugin.DirectoryName, name, StringComparison.OrdinalIgnoreCase));

        public static DiscoveredPlugin? FindDiscovered(string name) =>
            _discovered.FirstOrDefault(plugin =>
                string.Equals(plugin.Name, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(plugin.DirectoryName, name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(plugin.PackageName, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>Hot-reloads the whole package that contains <paramref name="name"/>.</summary>
        public static string? Reload(ServerConfig config, string name) =>
            Reload(config, name, config.Plugins.CascadeReload, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        /// <summary>
        /// 重新计算同名提供方选择：把被本次记录取代、但仍在运行的旧提供方卸载，
        /// 保证同一个插件名只运行一份。返回 null 表示本次记录仍是提供方；
        /// 否则返回被落选的原因（该包的入口不应加载）。
        /// </summary>
        private static string? ReconcileProviderSelection(PackageRecord record)
        {
            var snapshot = _records
                .Where(candidate => !string.Equals(candidate.Stem, record.Stem, StringComparison.OrdinalIgnoreCase))
                .ToList();
            snapshot.Add(record);
            Dictionary<string, ProviderChoice> choices = SelectProviders(snapshot);

            var unloaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (LoadedPlugin loaded in _loaded.ToArray())
            {
                // 本次包自己的旧实例由调用方在提交前卸载。
                if (string.Equals(loaded.DirectoryName, record.Stem, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!choices.TryGetValue(loaded.Name, out ProviderChoice? choice))
                    continue;
                // 该名字当前就是由这个已加载包提供：保留。
                if (string.Equals(choice.Package, loaded.DirectoryName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!unloaded.Add(loaded.DirectoryName))
                    continue;

                Log.Warn("Plugins", $"插件 '{loaded.Name}' 改由包 '{choice.Package}'（v{choice.Version}）提供，" +
                                    $"卸载原提供方 '{loaded.DirectoryName}'（{choice.Reason}）。");
                UnloadPackage(loaded.DirectoryName);
            }

            if (record.Entries.Count > 0 && record.Entries.All(entry => entry.ShadowedReason != null))
                return record.Entries[0].ShadowedReason;

            return null;
        }

        /// <summary>
        /// Transactional reload: the new package is validated and its instances are created in
        /// a fresh collectible context first. Only when that succeeds is the old version
        /// unloaded, so a broken update never replaces a working plugin.
        /// </summary>
        private static string? Reload(ServerConfig config, string name, bool cascade, HashSet<string> visited)
        {
            DiscoveredPlugin? entry = FindDiscovered(name);
            string stem = entry?.PackageName ?? (name ?? "").Trim();
            if (stem.Length == 0)
                return $"找不到插件 '{name}'。";

            if (!visited.Add(stem))
                return null;

            string? packagePath = ResolvePackagePath(stem);
            if (packagePath == null)
                return $"找不到插件 '{name}'。";

            PackageRecord record = CreateRecord(packagePath, config);
            if (record.Disabled)
            {
                UnloadPackage(stem);
                _records.RemoveAll(candidate => string.Equals(candidate.Stem, stem, StringComparison.OrdinalIgnoreCase));
                _records.Add(record);
                RefreshRows();
                return $"插件包 '{stem}' 当前已禁用，先执行 plugins enable {name}。";
            }

            string? shadowed = ReconcileProviderSelection(record);
            if (shadowed != null)
            {
                UnloadPackage(stem);
                _records.RemoveAll(candidate => string.Equals(candidate.Stem, stem, StringComparison.OrdinalIgnoreCase));
                _records.Add(record);
                RefreshRows();
                return $"插件包 '{stem}' 未加载：{shadowed}。";
            }

            PreparedLoad prepared = Prepare(record, config);
            if (prepared.Error != null)
            {
                Discard(prepared);

                // A brand new package that cannot load should still be visible as Failed.
                PackageRecord? existing = _records.FirstOrDefault(candidate =>
                    string.Equals(candidate.Stem, stem, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    record.Failed = true;
                    record.Failure = prepared.Error;
                    _records.Add(record);
                }
                else
                {
                    // The old version keeps running; still record why the new one was rejected.
                    existing.DependencyProblem = prepared.Error;
                }

                RefreshRows();
                return $"重载 '{stem}' 失败（已保留旧版本）：{prepared.Error}";
            }

            UnloadPackage(stem);
            _records.RemoveAll(candidate => string.Equals(candidate.Stem, stem, StringComparison.OrdinalIgnoreCase));
            _records.Add(record);
            Commit(record, prepared, startNow: true);
            RefreshRows();
            Log.Info("Plugins", $"Reloaded plugin package '{stem}'.");

            if (cascade)
                ReloadDependents(config, record, visited);

            return null;
        }

        /// <summary>Reloads every loaded package that depends on <paramref name="updated"/>.</summary>
        private static void ReloadDependents(ServerConfig config, PackageRecord updated, HashSet<string> visited)
        {
            var names = new HashSet<string>(updated.ExportedNames, StringComparer.OrdinalIgnoreCase);
            string[] dependents = _records
                .Where(record => !record.Disabled &&
                                 !record.Failed &&
                                 !string.Equals(record.Stem, updated.Stem, StringComparison.OrdinalIgnoreCase) &&
                                 !visited.Contains(record.Stem) &&
                                 record.Dependencies.Concat(record.SoftDependencies)
                                     .Select(dependency => PluginDependency.Parse(dependency).Name)
                                     .Any(names.Contains))
                .Select(record => record.Stem)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (string dependent in dependents)
            {
                Log.Info("Plugins", $"Cascade reload of '{dependent}' (depends on '{updated.Stem}').");
                string? error = Reload(config, dependent, cascade: true, visited);
                if (error != null)
                    Log.Warn("Plugins", $"Cascade reload failed: {error}");
            }
        }

        /// <summary>Resolves a package stem to a development folder or a <c>.vsp</c> file.</summary>
        private static string? ResolvePackagePath(string stem)
        {
            if (ServerConfig.Current.Plugins.DevelopmentMode)
            {
                string folder = Path.Combine(RootDirectory, stem);
                if (PluginPackage.IsDevelopmentPackage(folder))
                    return folder;
            }

            string package = Path.Combine(RootDirectory, stem + ".vsp");
            return File.Exists(package) ? package : null;
        }

        /// <summary>True when <paramref name="stem"/> has a loadable source (folder or .vsp).</summary>
        internal static bool HasPackageSource(string stem) =>
            !string.IsNullOrWhiteSpace(stem) && ResolvePackagePath(stem) != null;

        /// <summary>
        /// Reloads every enabled package in dependency order: a dependency is always reloaded
        /// before the plugins that consume it. Disabled packages are skipped; a failure keeps
        /// the previous version running (same transactional rules as <c>plugins reload</c>).
        /// </summary>
        public static string ReloadAll(ServerConfig config)
        {
            List<PackageRecord> snapshot = _records.ToList();
            int disabled = snapshot.Where(record => record.Disabled)
                .Select(record => record.Stem)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();

            var stems = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PackageRecord record in SolveLoadOrder(snapshot, reportFailures: false))
            {
                if (record.Disabled || !seen.Add(record.Stem))
                    continue;
                stems.Add(record.Stem);
            }

            Log.Info("Plugins", stems.Count == 0
                ? "Reload all: no enabled packages."
                : $"Reload all: {stems.Count} package(s) in dependency order: {string.Join(" -> ", stems)}");

            var failures = new List<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string stem in stems)
            {
                string? error = Reload(config, stem, cascade: false, visited);
                if (error != null)
                    failures.Add(error);
            }

            string skipped = disabled > 0 ? $"（跳过 {disabled} 个已禁用）" : "";
            return failures.Count == 0
                ? $"已按依赖顺序重载 {stems.Count} 个插件包{skipped}。"
                : $"已按依赖顺序重载 {stems.Count} 个插件包{skipped}，{failures.Count} 个失败：{string.Join("；", failures)}";
        }

        /// <summary>Dependency counters shown by <c>plugins doctor</c>.</summary>
        internal static (int Hard, int Soft, int Order, IReadOnlyList<string> Cycles, IReadOnlyList<string> Problems) DependencySummary()
        {
            int hard = 0, soft = 0, order = 0;
            var cycles = new List<string>();
            var problems = new List<string>();
            foreach (PackageRecord record in _records)
            {
                hard += record.Dependencies.Count();
                soft += record.SoftDependencies.Count();
                order += record.LoadBefore.Count() + record.LoadAfter.Count();
                if (!string.IsNullOrWhiteSpace(record.DependencyCycle))
                    cycles.Add($"{record.Stem}: {record.DependencyCycle}");
                if (!string.IsNullOrWhiteSpace(record.DependencyProblem))
                    problems.Add(record.DependencyProblem!);
            }

            return (hard, soft, order, cycles, problems);
        }

        /// <summary>Cycle chains and unmet-dependency reasons keyed by package stem (WebUI panel).</summary>
        internal static (IReadOnlyDictionary<string, string> Cycles, IReadOnlyDictionary<string, string> Problems) GetDependencyDiagnostics()
        {
            var cycles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var problems = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (PackageRecord record in _records)
            {
                if (!string.IsNullOrWhiteSpace(record.DependencyCycle))
                    cycles[record.Stem] = record.DependencyCycle!;
                if (!string.IsNullOrWhiteSpace(record.DependencyProblem))
                    problems[record.Stem] = record.DependencyProblem!;
            }

            return (cycles, problems);
        }

        /// <summary>Loads (or reloads) a package that was just installed.</summary>
        public static string? LoadInstalled(ServerConfig config, string stem)
        {
            string? packagePath = ResolvePackagePath(stem);
            if (packagePath == null)
                return $"找不到插件包 {stem}.vsp。";

            // Replacing a package must fully unload the previous instance (and its collectible
            // load context) before the new files are published, so both versions never run.
            PackageRecord record = CreateRecord(packagePath, config);
            if (record.Disabled)
            {
                UnloadPackage(stem);
                _records.RemoveAll(candidate => string.Equals(candidate.Stem, stem, StringComparison.OrdinalIgnoreCase));
                _records.Add(record);
                RefreshRows();
                return $"插件包 '{stem}' 已安装但处于禁用状态（{record.DisabledReason}）。";
            }

            string? shadowed = ReconcileProviderSelection(record);
            if (shadowed != null)
            {
                UnloadPackage(stem);
                _records.RemoveAll(candidate => string.Equals(candidate.Stem, stem, StringComparison.OrdinalIgnoreCase));
                _records.Add(record);
                RefreshRows();
                return $"插件包 '{stem}' 未加载：{shadowed}。";
            }

            PreparedLoad prepared = Prepare(record, config);
            if (prepared.Error != null)
            {
                Discard(prepared);
                RefreshRows();
                return $"加载 '{stem}' 失败：{prepared.Error}";
            }

            UnloadPackage(stem);
            _records.RemoveAll(candidate => string.Equals(candidate.Stem, stem, StringComparison.OrdinalIgnoreCase));
            _records.Add(record);
            Commit(record, prepared, startNow: true);
            RefreshRows();
            return null;
        }

        public static string? SetEnabled(ServerConfig config, string name, bool enabled)
        {
            DiscoveredPlugin? entry = FindDiscovered(name);
            if (entry == null)
                return $"找不到插件 '{name}'。";

            PackageRecord? record = _records.FirstOrDefault(r =>
                string.Equals(r.Stem, entry.PackageName, StringComparison.OrdinalIgnoreCase));
            if (record == null)
                return $"找不到插件包 '{entry.PackageName}'。";

            bool packageLevel = string.Equals(name, record.Stem, StringComparison.OrdinalIgnoreCase) ||
                                !record.Manifest.IsBundle;

            config.Plugins.Disabled.RemoveAll(item =>
                (enabled && (string.Equals(item, name, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(item, record.Stem, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(item, record.FileName, StringComparison.OrdinalIgnoreCase))) ||
                (!enabled && false));

            if (!enabled)
                config.Plugins.Disabled.Add(packageLevel ? record.Stem : entry.Name);

            if (enabled)
            {
                string marker = record.IsDirectory
                    ? Path.Combine(record.JarPath, ".disabled")
                    : record.JarPath + ".disabled";
                if (File.Exists(marker))
                {
                    try { File.Delete(marker); }
                    catch (Exception ex) { return $"无法移除 .disabled 标记：{ex.Message}"; }
                }
            }

            ApplyDisabledState(record, config);

            if (!enabled)
            {
                if (packageLevel)
                {
                    UnloadPackage(record.Stem);
                }
                else
                {
                    LoadedPlugin? running = FindLoadedExact(entry.Name);
                    if (running != null)
                        Unload(running, callShutdown: true);
                }
            }
            else
            {
                // Re-read permissions/entries from disk and start the package.
                UnloadPackage(record.Stem);
                _records.Remove(record);
                PackageRecord fresh = CreateRecord(record.JarPath, config);
                _records.Add(fresh);
                if (!fresh.Disabled)
                {
                    string? shadowed = ReconcileProviderSelection(fresh);
                    if (shadowed != null)
                    {
                        Log.Warn("Plugins", $"插件包 '{fresh.Stem}' 未加载：{shadowed}。");
                    }
                    else
                    {
                        PreparedLoad prepared = Prepare(fresh, config);
                        if (prepared.Error != null)
                        {
                            fresh.Failed = true;
                            fresh.Failure = prepared.Error;
                            Discard(prepared);
                            Log.Error("Plugins", $"{fresh.Stem}: {fresh.Failure}");
                        }
                        else
                        {
                            Commit(fresh, prepared, startNow: true);
                        }
                    }
                }
            }

            if (!ConfigLoader.Save())
                Log.Warn("Plugins", "Could not persist Plugins.Disabled to config.json.");

            RefreshRows();
            Log.Info("Plugins", $"{(enabled ? "Enabled" : "Disabled")} plugin '{(packageLevel ? record.Stem : entry.Name)}'.");
            return null;
        }

        /// <summary>
        /// Deletes a plugin package (<c>.vsp</c>) from disk. The plugin is shut down first; its
        /// writable data folder is intentionally kept so reinstalling it restores the same settings.
        /// </summary>
        public static string? Delete(ServerConfig config, string name)
        {
            DiscoveredPlugin? entry = FindDiscovered(name);
            if (entry == null)
                return $"找不到插件 '{name}'。";

            PackageRecord? record = _records.FirstOrDefault(r =>
                string.Equals(r.Stem, entry.PackageName, StringComparison.OrdinalIgnoreCase));

            if (record is { IsDirectory: true })
                return $"'{entry.PackageName}' 是开发目录包，请手动删除 {record.JarPath}。";

            UnloadPackage(entry.PackageName);

            string packagePath = record?.JarPath ?? Path.Combine(RootDirectory, entry.PackageName + ".vsp");
            try
            {
                if (File.Exists(packagePath))
                    File.Delete(packagePath);
                if (File.Exists(packagePath + ".disabled"))
                    File.Delete(packagePath + ".disabled");
            }
            catch (Exception ex)
            {
                return $"删除 '{entry.Name}' 失败：{ex.Message}";
            }

            config.Plugins.Disabled.RemoveAll(item =>
                string.Equals(item, entry.PackageName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item, entry.Name, StringComparison.OrdinalIgnoreCase));
            _records.RemoveAll(r => string.Equals(r.Stem, entry.PackageName, StringComparison.OrdinalIgnoreCase));

            if (!ConfigLoader.Save())
                Log.Warn("Plugins", "Could not persist Plugins.Disabled to config.json.");

            RefreshRows();
            Log.Info("Plugins", $"Deleted plugin package '{entry.PackageName}' ({packagePath}); data folder kept.");
            return null;
        }

        private static void UnloadPackage(string stem)
        {
            foreach (LoadedPlugin plugin in _loaded
                         .Where(plugin => string.Equals(plugin.DirectoryName, stem, StringComparison.OrdinalIgnoreCase))
                         .ToArray())
            {
                Unload(plugin, callShutdown: true);
            }
        }

        // ------------------------------------------------------------------ context

        private sealed class PluginContext : IPluginContext, IDisposable
        {
            private readonly LoadedPlugin _plugin;
            private readonly PluginAccess _access;
            private readonly PluginLogger _logger;
            private readonly PluginEvents _events;
            private readonly PluginGameApi _game;
            private readonly PluginPlayerService _players;
            private readonly PluginWorldService _world;
            private readonly PluginItemService _items;
            private readonly PluginFarmService _farm;
            private readonly PluginNpcService _npcs;
            private readonly PluginQuestService _quests;
            private readonly PluginRecipeService _recipes;
            private readonly PluginMuseumService _museum;
            private readonly PluginBundleService _bundles;
            private readonly PluginMonsterService _monsters;
            private readonly PluginSpecialOrderService _specialOrders;
            private readonly PluginShopService _shops;
            private readonly PluginWorldStateService _worldState;
            private readonly PluginServerControl _control;
            private readonly PluginAdminService _admin;
            private readonly PluginModRegistry _modRegistry;
            private readonly GameDataApi _data;
            private readonly PluginModDataService _modData;
            private readonly PluginSaveData _saveData;
            private readonly PluginHelper _helper;
            private readonly PluginServices _services;
            private readonly PluginSchedulerService _scheduler;
            private readonly PluginPermissionService _permissions;
            private readonly PluginClaimService _claims;
            private readonly PluginContainerLockService _containerLocks;
            private readonly PluginChestMenuService _menus;
            private readonly PluginTestService _tests;
            private readonly PluginCommandService _commands;
            private readonly PluginResourceService _resources;
            private readonly PluginLocalizationService _localization;
            private readonly PluginAdvancedApi _advanced;
            private readonly PluginJsonSerializer _json = new();

            public PluginContext(LoadedPlugin plugin, PluginEvents events)
            {
                _plugin = plugin;
                _events = events;
                PluginDirectory = plugin.FolderPath;
                DataDirectory = Path.Combine(plugin.FolderPath, "data");
                _access = plugin.Access ?? new PluginAccess(plugin.Name, plugin.Manifest.Permissions);
                _logger = new PluginLogger(plugin.Name);
                _players = new PluginPlayerService(_access);
                _world = new PluginWorldService(_access);
                _items = new PluginItemService();
                _farm = new PluginFarmService(_access);
                _npcs = new PluginNpcService(_access);
                _quests = new PluginQuestService(_access, _players);
                _recipes = new PluginRecipeService(_access, _players);
                _museum = new PluginMuseumService();
                _bundles = new PluginBundleService();
                _monsters = new PluginMonsterService(_access);
                _specialOrders = new PluginSpecialOrderService(_access);
                _shops = new PluginShopService();
                _worldState = new PluginWorldStateService(_access);
                _control = new PluginServerControl(_access, _world, _players);
                _admin = new PluginAdminService(_access);
                _modRegistry = new PluginModRegistry();
                _data = new GameDataApi();
                _modData = new PluginModDataService(_access);
                _saveData = new PluginSaveData(_access, plugin.Name);
                _services = new PluginServices(plugin.Name);
                _scheduler = new PluginSchedulerService(plugin.Name);
                _permissions = new PluginPermissionService(_access, DataDirectory, plugin.Name);
                _claims = new PluginClaimService(_access);
                _containerLocks = new PluginContainerLockService(_access);
                _menus = new PluginChestMenuService(plugin.Name, _access);
                _tests = new PluginTestService(plugin.Name);
                _game = new PluginGameApi(_access, _players, _world, _scheduler);
                _commands = new PluginCommandService(plugin, _access, _permissions);
                _resources = new PluginResourceService(plugin.Instance.GetType().Assembly, PluginDirectory);
                _localization = new PluginLocalizationService(_resources);
                _helper = new PluginHelper(_modRegistry, _data, _modData, _saveData, _world, _players,
                    _monsters, _specialOrders, _shops, _events, _commands, _localization, _logger);
                _advanced = new PluginAdvancedApi(plugin.Name, _access, plugin.Manifest,
                    PluginDirectory, _players, _events);
                Storage = new PluginStorage(DataDirectory, plugin.Name);
                Messaging = new PluginMessaging(plugin.Name);
            }

            public string PluginName => _plugin.Name;
            public int ApiVersion => PluginApiVersion.Current;
            public string PluginDirectory { get; }
            public string DataDirectory { get; }
            public PluginManifest Manifest => _plugin.Manifest;
            public IPluginLogger Logger => _logger;
            public IServerInfo Server => new ServerInfoSnapshot();
            public IPluginEvents Events => _events;
            public IPlayerService Players => _players;
            public IWorldService World => _world;
            public IItemService Items => _items;
            public IFarmService Farm => _farm;
            public INpcService Npcs => _npcs;
            public IQuestService Quests => _quests;
            public IRecipeService Recipes => _recipes;
            public IMuseumService Museum => _museum;
            public IBundleService Bundles => _bundles;
            public IMonsterService Monsters => _monsters;
            public ISpecialOrderService SpecialOrders => _specialOrders;
            public IShopService Shops => _shops;
            public IWorldStateService WorldState => _worldState;
            public IServerControl Control => _control;

            public IAdminService Admin => _admin;
            public IModRegistry ModRegistry => _modRegistry;
            public IGameDataService Data => _data;
            public IModDataService ModData => _modData;
            public IPluginSaveData SaveData => _saveData;
            public IPluginHelper Helper => _helper;
            public IAdvancedPluginApi Advanced => _advanced;
            public ICompatibilityService Compatibility => _advanced.Compatibility;
            public IPluginServiceRegistry Services => _services;
            internal PluginServices ServiceRegistry => _services;
            public IPluginMetrics Metrics => PluginMetrics.SnapshotOrEmpty(_plugin.Name);
            public ISchedulerService Scheduler => _scheduler;
            public IPluginTestService Tests => _tests;
            public IPermissionService PermissionService => _permissions;
            public IClaimService Claims => _claims;
            public IContainerLockService ContainerLocks => _containerLocks;
            public IChestMenuService Menus => _menus;
            public IPluginTextService Text { get; } = new PluginTextService();
            public IResourceService Resources => _resources;
            public ILocalizationService Localization => _localization;
            public ICommandService Commands => _commands;
            public IPluginMessaging Messaging { get; }
            public IPluginStorage Storage { get; }
            public IGameApi Game => _game;

            public IReadOnlyList<string> LoadedPlugins =>
                PluginHost.Loaded.Select(plugin => plugin.Name).ToArray();

            public IReadOnlyList<string> Permissions => _access.Granted.OrderBy(value => value).ToArray();

            public bool HasPermission(string permission) => _access.Has(permission);

            public void RegisterCommand(
                string name,
                string usage,
                string description,
                Action<PluginCommandContext> handler,
                CommandPermission permission = CommandPermission.Player,
                params string[] aliases) =>
                _commands.Register(name, usage, description, handler, permission, aliases);

            public void BroadcastChat(string message)
            {
                if (!_access.Has(PluginPermissions.Chat))
                {
                    _logger.Warn(_access.Denied(PluginPermissions.Chat));
                    return;
                }
                if (!PluginRateLimiter.Allow(_access.PluginName, "chat", ServerConfig.Current.Plugins.ChatsPerMinute))
                {
                    _logger.Warn("插件聊天频率超限，已丢弃广播。");
                    return;
                }
                ServerChat.Broadcast(message);
            }

            public T GetConfig<T>(string fileName = "config.json") where T : new()
            {
                string path = ResolveConfigPath(fileName);
                try
                {
                    if (!File.Exists(path))
                    {
                        var fresh = new T();
                        SaveConfig(fresh, fileName);
                        return fresh;
                    }

                    string text = File.ReadAllText(path);
                    string merged = PluginConfigMerger.Merge(text, _json.Serialize(new T()), out bool changed);
                    if (changed)
                    {
                        string temp = path + ".tmp";
                        File.WriteAllText(temp, merged);
                        File.Move(temp, path, overwrite: true);
                        _logger.Debug($"{fileName} 缺少的配置项已用默认值补全。");
                    }

                    return _json.Deserialize<T>(merged) ?? new T();
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Could not read {fileName}: {ex.Message}. Using defaults.");
                    return new T();
                }
            }

            public bool SaveConfig<T>(T config, string fileName = "config.json")
            {
                string path = ResolveConfigPath(fileName);
                try
                {
                    Directory.CreateDirectory(PluginDirectory);
                    string temp = path + ".tmp";
                    File.WriteAllText(temp, _json.Serialize(config));
                    File.Move(temp, path, overwrite: true);
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Could not write {fileName}: {ex.Message}");
                    return false;
                }
            }

            private string ResolveConfigPath(string fileName) =>
                Path.Combine(PluginDirectory, string.IsNullOrWhiteSpace(fileName) ? "config.json" : fileName);

            public void Dispose()
            {
                _menus.Dispose();
                _permissions.Dispose();
                _advanced.Dispose();
            }
        }

        private sealed class PluginSchedulerService : ISchedulerService
        {
            private readonly string _plugin;

            public PluginSchedulerService(string plugin)
            {
                _plugin = plugin;
            }

            public Guid Schedule(TimeSpan interval, Action action) => PluginScheduler.Schedule(_plugin, interval, Guard(action, "定时任务"));
            public Guid ScheduleDaily(Action action) => PluginScheduler.ScheduleDaily(_plugin, Guard(action, "每日任务"));
            public Guid ScheduleOnce(TimeSpan delay, Action action) => PluginScheduler.ScheduleOnce(_plugin, delay, Guard(action, "一次性任务"));
            public bool Cancel(Guid id) => PluginScheduler.Cancel(_plugin, id);
            public void CancelAll() => PluginScheduler.CancelAll(_plugin);
            public int Count => PluginScheduler.CountFor(_plugin);

            public void RunOnMainThread(Action action)
            {
                if (action == null)
                    return;
                Program.RunOnMainThread(Guard(action, "主线程任务"));
            }

            public Task RunAsync(Action action)
            {
                if (action == null)
                    return Task.CompletedTask;

                return Task.Run(() =>
                {
                    PluginMetrics.RecordTask(_plugin);
                    long start = Stopwatch.GetTimestamp();
                    long allocStart = GC.GetAllocatedBytesForCurrentThread();
                    bool failed = false;
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        PluginMetrics.RecordTaskError(_plugin, ex);
                        Log.Error("Plugins", $"Async task of '{_plugin}' threw an exception", ex);
                    }
                    finally
                    {
                        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                        PluginMetrics.RecordTaskDuration(_plugin, elapsed);
                        PluginProfiler.Record(_plugin, PluginActivityKind.Task, "异步任务", elapsed, failed, allocated);
                    }
                });
            }

            public Task<T> RunAsync<T>(Func<T> action)
            {
                if (action == null)
                    return Task.FromResult(default(T)!);

                return Task.Run(() =>
                {
                    PluginMetrics.RecordTask(_plugin);
                    long start = Stopwatch.GetTimestamp();
                    long allocStart = GC.GetAllocatedBytesForCurrentThread();
                    bool failed = false;
                    try
                    {
                        return action();
                    }
                    catch (Exception ex)
                    {
                        failed = true;
                        PluginMetrics.RecordTaskError(_plugin, ex);
                        Log.Error("Plugins", $"Async task of '{_plugin}' threw an exception", ex);
                        return default!;
                    }
                    finally
                    {
                        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                        PluginMetrics.RecordTaskDuration(_plugin, elapsed);
                        PluginProfiler.Record(_plugin, PluginActivityKind.Task, "异步任务", elapsed, failed, allocated);
                    }
                });
            }

            private Action Guard(Action action, string label) => () =>
            {
                PluginMetrics.RecordTask(_plugin);
                long start = Stopwatch.GetTimestamp();
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                bool failed = false;
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    failed = true;
                    PluginMetrics.RecordTaskError(_plugin, ex);
                    throw;
                }
                finally
                {
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                    PluginMetrics.RecordTaskDuration(_plugin, elapsed);
                    PluginProfiler.Record(_plugin, PluginActivityKind.Task, label, elapsed, failed, allocated);
                }
            };
        }

        private sealed class PluginCommandService : ICommandService
        {
            private readonly LoadedPlugin _plugin;
            private readonly PluginAccess _access;
            private readonly IPermissionService _permissions;
            private readonly Dictionary<string, long> _cooldowns = new(StringComparer.OrdinalIgnoreCase);

            public PluginCommandService(LoadedPlugin plugin, PluginAccess access, IPermissionService permissions)
            {
                _plugin = plugin;
                _access = access;
                _permissions = permissions;
            }

            public ICommandBuilder Create(string name) => new PluginCommandBuilder(this, name);

            public void Register(
                string name,
                string usage,
                string description,
                Action<PluginCommandContext> handler,
                CommandPermission permission = CommandPermission.Player,
                params string[] aliases)
            {
                if (!TryRegister(name, usage, description, handler, permission, aliases))
                    Log.Warn("Plugins", $"Plugin '{_plugin.Name}' could not register command '{name}' (name or alias already in use).");
            }

            public bool TryRegister(
                string name,
                string usage,
                string description,
                Action<PluginCommandContext> handler,
                CommandPermission permission = CommandPermission.Player,
                params string[] aliases) =>
                RegisterCore(name, usage, description, handler, permission, aliases, null, TimeSpan.Zero);

            internal bool RegisterCore(
                string name,
                string usage,
                string description,
                Action<PluginCommandContext> handler,
                CommandPermission permission,
                string[] aliases,
                string? permissionNode,
                TimeSpan cooldown)
            {
                if (string.IsNullOrWhiteSpace(name) || handler == null)
                    return false;

                if (Program.CommandRegistry.Find(name) != null)
                    return false;

                string[] safeAliases = aliases ?? Array.Empty<string>();
                foreach (string alias in safeAliases)
                {
                    if (!string.IsNullOrWhiteSpace(alias) && Program.CommandRegistry.Find(alias) != null)
                        return false;
                }

                var command = new ServerCommand(
                    name,
                    usage,
                    description,
                    context =>
                    {
                        var pluginContext = new PluginCommandContext(context);
                        if (!context.IsConsole &&
                            !string.IsNullOrWhiteSpace(permissionNode) &&
                            !_permissions.Has(context.SenderName, permissionNode))
                        {
                            pluginContext.ReplyError($"缺少权限 '{permissionNode}'。");
                            return;
                        }

                        if (!context.IsConsole && cooldown > TimeSpan.Zero)
                        {
                            string key = $"{context.SenderId}|{name}";
                            long now = Environment.TickCount64;
                            if (_cooldowns.TryGetValue(key, out long until) && until > now)
                            {
                                pluginContext.ReplyError($"命令冷却中，请 {Math.Ceiling((until - now) / 1000d):0} 秒后再试。");
                                return;
                            }
                            _cooldowns[key] = now + (long)cooldown.TotalMilliseconds;
                        }

                        PluginMetrics.RecordCommand(_plugin.Name);
                        long start = Stopwatch.GetTimestamp();
                        long allocStart = GC.GetAllocatedBytesForCurrentThread();
                        bool failed = false;
                        try
                        {
                            handler(pluginContext);
                        }
                        catch (Exception ex)
                        {
                            failed = true;
                            PluginMetrics.RecordCommandError(_plugin.Name, ex);
                            // Isolate the failure: a plugin command must never bubble into the
                            // server loop or abort the remaining command batch.
                            Log.Error("Plugins", $"'{_plugin.Name}' 命令 '{name}' 抛出异常", ex);
                            pluginContext.ReplyError($"命令执行失败：{ex.Message}");
                        }
                        finally
                        {
                            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                            PluginMetrics.RecordCommandDuration(_plugin.Name, elapsed);
                            PluginProfiler.Record(_plugin.Name, PluginActivityKind.Command, name, elapsed, failed, allocated);

                            int warnMs = ServerConfig.Current?.Diagnostics?.PluginHandlerWarnMs ?? 0;
                            if (warnMs > 0 && elapsed >= warnMs)
                                ReportSlowCommand(_plugin.Name, name, elapsed, warnMs);
                        }
                    },
                    permission,
                    CommandScope.All,
                    safeAliases);

                Program.CommandRegistry.Register(command);
                _plugin._commands.Add(command);
                Log.Debug("Plugins", $"{_plugin.Name} registered command '{name}'.");
                return true;
            }

            public bool Exists(string name) =>
                !string.IsNullOrWhiteSpace(name) && Program.CommandRegistry.Find(name) != null;

            public bool Unregister(string name)
            {
                ServerCommand? command = _plugin._commands.FirstOrDefault(c =>
                    string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                if (command == null)
                    return false;

                Program.CommandRegistry.Unregister(command);
                _plugin._commands.Remove(command);
                return true;
            }

            public string Execute(string commandLine)
            {
                string? denied = PluginCommandGuard.Check(commandLine, _access);
                if (denied != null)
                    return denied;
                if (!PluginRateLimiter.Allow(_plugin.Name, "command", ServerConfig.Current.Plugins.CommandsPerMinute))
                    return "ERROR: 插件命令调用频率超限。";

                string line = (commandLine ?? "").Trim().TrimStart('/');
                if (line.Length == 0)
                    return "";

                Log.Info("PluginAudit", $"'{_plugin.Name}' Execute: {line}");
                var output = new StringCommandOutput();
                Program.ExecuteCommand(line, CommandSource.Console, "Plugin:" + _plugin.Name, 0, output);
                return output.ToString();
            }

            public IReadOnlyList<string> Names =>
                _plugin._commands.Select(command => command.Name).ToArray();

            private sealed class PluginCommandBuilder : ICommandBuilder
            {
                private readonly PluginCommandService _service;
                private readonly string _name;
                private string _description = "";
                private string _usage = "";
                private string? _permissionNode;
                private string[] _aliases = Array.Empty<string>();
                private TimeSpan _cooldown;
                private Action<PluginCommandContext>? _handler;

                public PluginCommandBuilder(PluginCommandService service, string name)
                {
                    _service = service;
                    _name = name;
                    _usage = name;
                }

                public ICommandBuilder Description(string description)
                {
                    _description = description ?? "";
                    return this;
                }

                public ICommandBuilder Usage(string usage)
                {
                    _usage = string.IsNullOrWhiteSpace(usage) ? _name : usage;
                    return this;
                }

                public ICommandBuilder Permission(string permissionNode)
                {
                    _permissionNode = string.IsNullOrWhiteSpace(permissionNode) ? null : permissionNode.Trim();
                    return this;
                }

                public ICommandBuilder Aliases(params string[] aliases)
                {
                    _aliases = aliases ?? Array.Empty<string>();
                    return this;
                }

                public ICommandBuilder Cooldown(TimeSpan cooldown)
                {
                    _cooldown = cooldown < TimeSpan.Zero ? TimeSpan.Zero : cooldown;
                    return this;
                }

                public ICommandBuilder Executor(Action<PluginCommandContext> handler)
                {
                    _handler = handler;
                    return this;
                }

                public bool Register() =>
                    _handler != null &&
                    _service.RegisterCore(
                        _name,
                        _usage,
                        _description,
                        _handler,
                        CommandPermission.Player,
                        _aliases,
                        _permissionNode,
                        _cooldown);
            }
        }
    }
}
