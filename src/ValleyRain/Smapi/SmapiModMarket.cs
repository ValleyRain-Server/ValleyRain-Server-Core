#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ValleyRain.Smapi
{
    /// <summary>One installed mod that has a newer market version.</summary>
    internal sealed class ModMarketUpdate
    {
        public string ModId { get; init; } = "";
        public string Source { get; init; } = "";
        public string Name { get; init; } = "";
        public string Folder { get; init; } = "";
        public string InstalledVersion { get; init; } = "";
        public string LatestVersion { get; init; } = "";
        public string FileId { get; init; } = "";
        public string PageUrl { get; init; } = "";
    }

    /// <summary>Snapshot of the market worker, polled by the Web UI and console.</summary>
    internal sealed class ModMarketStatus
    {
        public bool Enabled { get; init; }
        public bool Busy { get; init; }
        public string Stage { get; init; } = "";
        public int Percent { get; init; }
        public string Message { get; init; } = "";
        public string Root { get; init; } = "";
        public bool NexusConfigured { get; init; }
        public bool CurseForgeConfigured { get; init; }
        public bool NexusKeyBuiltIn { get; init; }
        public bool CurseForgeKeyBuiltIn { get; init; }
        public int UpdateCheckHours { get; init; }
        public DateTime? LastCheckUtc { get; init; }
        public string LastCheckSummary { get; init; } = "";
        public IReadOnlyList<ModMarketUpdate> Updates { get; init; } = Array.Empty<ModMarketUpdate>();
    }

    /// <summary>
    /// SMAPI mod market: search NexusMods / CurseForge, install archives into <c>mods/</c>,
    /// check installed mods for updates, keep replaced folders in <c>mods/.trash</c>.
    /// Downloads run on a background task so the simulation thread is never blocked.
    /// </summary>
    internal static class SmapiModMarket
    {
        private const string Category = "SMAPI";
        private const string InstallInfoFile = ".market.json";
        private const string IncomingFolder = ".incoming";
        private const long MaxArchiveBytes = 512L * 1024 * 1024;
        private const long MaxExtractedBytes = 2L * 1024 * 1024 * 1024;
        private const int MaxArchiveEntries = 50_000;

        private static readonly object Sync = new();

        private static bool _busy;
        private static int _mutationCount;
        private static string _stage = "";
        private static int _percent;
        private static string _message = "";
        private static DateTime? _lastCheckUtc;
        private static string _lastCheckSummary = "";
        private static long _lastCheckMs;
        private static bool _checkRunning;
        private static IReadOnlyList<ModMarketUpdate> _updates = Array.Empty<ModMarketUpdate>();

        // ------------------------------------------------------------------ configuration

        internal static ServerConfig.ModMarketSection Config =>
            ServerConfig.Current.ModMarket ??= new ServerConfig.ModMarketSection();

        internal static string NexusApiKey
        {
            get
            {
                string custom = Config.NexusApiKey?.Trim() ?? "";
                return custom.Length > 0 ? custom : BuiltInKeys.NexusApiKey;
            }
        }

        internal static string CurseForgeApiKey
        {
            get
            {
                string custom = Config.CurseForgeApiKey?.Trim() ?? "";
                return custom.Length > 0 ? custom : BuiltInKeys.CurseForgeApiKey;
            }
        }

        /// <summary>Whether the effective key was compiled into this build (config.json has no custom key).</summary>
        internal static bool NexusKeyFromBuild =>
            (Config.NexusApiKey?.Trim() ?? "").Length == 0 && BuiltInKeys.NexusApiKey.Length > 0;

        internal static bool CurseForgeKeyFromBuild =>
            (Config.CurseForgeApiKey?.Trim() ?? "").Length == 0 && BuiltInKeys.CurseForgeApiKey.Length > 0;

        internal static string ModsRoot => SmapiModHost.ModsRoot;

        internal static bool Enabled => Config.Enabled && !string.IsNullOrWhiteSpace(ModsRoot);

        /// <summary>Folder name used for parked mods (disabled/replaced), relative to <c>mods/</c>.</summary>
        internal static string TrashFolderName =>
            string.IsNullOrWhiteSpace(Config.TrashDirectory) ? ".trash" : Config.TrashDirectory.Trim();

        /// <summary>True after an install/update/remove that only takes effect on the next start.</summary>
        internal static bool RestartPending { get; private set; }

        internal static void MarkRestartPending() => RestartPending = true;

        internal static void ClearRestartPending() => RestartPending = false;

        /// <summary>Update keys/cadence in <c>config.json</c> and clear source caches. Null keeps a key.</summary>
        internal static string? SaveConfiguration(string? nexusKey, string? curseForgeKey, int updateCheckHours)
        {
            ServerConfig config = ServerConfig.Current;
            config.ModMarket ??= new ServerConfig.ModMarketSection();
            if (nexusKey != null)
                config.ModMarket.NexusApiKey = nexusKey == "-" ? "" : nexusKey.Trim();
            if (curseForgeKey != null)
                config.ModMarket.CurseForgeApiKey = curseForgeKey == "-" ? "" : curseForgeKey.Trim();
            if (updateCheckHours >= 0)
                config.ModMarket.UpdateCheckHours = Math.Clamp(updateCheckHours, 0, 168);

            SmapiModMarketApi.ResetCache();
            if (!ConfigLoader.Save())
                return "保存 config.json 失败。";
            return null;
        }

        internal static string? SaveCatalogSource(string source)
        {
            Config.CatalogSource = (source ?? "").Trim().ToLowerInvariant() switch
            {
                "gitee" => "gitee",
                "official" or "api" or "key" => "official",
                _ => "github"
            };

            return ConfigLoader.Save() ? null : "保存 config.json 失败。";
        }

        internal static ModMarketStatus GetStatus()
        {
            lock (Sync)
            {
                return new ModMarketStatus
                {
                    Enabled = Enabled,
                    Busy = _busy,
                    Stage = _stage,
                    Percent = _percent,
                    Message = _message,
                    Root = ModsRoot,
                    NexusConfigured = NexusApiKey.Length > 0,
                    CurseForgeConfigured = CurseForgeApiKey.Length > 0,
                    NexusKeyBuiltIn = NexusKeyFromBuild,
                    CurseForgeKeyBuiltIn = CurseForgeKeyFromBuild,
                    UpdateCheckHours = Config.UpdateCheckHours,
                    LastCheckUtc = _lastCheckUtc,
                    LastCheckSummary = _lastCheckSummary,
                    Updates = _updates
                };
            }
        }

        // ------------------------------------------------------------------ search

        /// <summary>Search every configured source (or a single one) and merge the results.</summary>
        internal static IReadOnlyList<ModMarketEntry> Search(string query, string source, int limit, out IReadOnlyList<string> errors)
            => Search(query, source, 1, limit, out _, out errors);

        /// <summary>Paged search across sources; <paramref name="total"/> sums each source's match count.</summary>
        internal static IReadOnlyList<ModMarketEntry> Search(string query, string source, int page, int pageSize, out int total, out IReadOnlyList<string> errors)
            => Search(query, source, page, pageSize, "popular", "all", out total, out errors);

        /// <summary>Paged search with sorting (<c>popular|updated|name</c>) and filtering (<c>all|installed|uninstalled</c>).</summary>
        internal static IReadOnlyList<ModMarketEntry> Search(string query, string source, int page, int pageSize, string sort, string only, out int total, out IReadOnlyList<string> errors)
        {
            var errorList = new List<string>();
            var entries = new List<ModMarketEntry>();
            total = 0;
            query = (query ?? "").Trim();
            sort = NormalizeSort(sort);
            only = NormalizeOnly(only);

            IEnumerable<string> sources = SmapiModMarketApi.NormalizeSource(source) switch
            {
                "Nexus" => new[] { "Nexus" },
                "CurseForge" => new[] { "CurseForge" },
                _ => new[] { "CurseForge", "Nexus" }
            };

            // Browsing "all sources" should not complain about sources that simply have no key.
            bool singleSource = SmapiModMarketApi.NormalizeSource(source).Length > 0;
            HashSet<string>? installedKeys = only == "all" ? null : InstalledMarketKeys();

            foreach (string current in sources)
            {
                // Nexus browsing is keyless (SMAPI compatibility catalogue); Forge needs the market enabled.
                bool configured = current == "Nexus" || Config.Enabled;
                if (!configured)
                {
                    if (singleSource)
                        errorList.Add($"{current}：未配置 API Key。");
                    continue;
                }

                IReadOnlyList<ModMarketEntry> found = SmapiModMarketApi.Search(
                    current, query, page, pageSize, sort, only, installedKeys, out int foundTotal, out string? error);
                if (error != null)
                    errorList.Add($"{current}：{error}");
                total += foundTotal;
                entries.AddRange(found);
            }

            errors = errorList;
            return entries;
        }

        internal static string NormalizeSort(string? sort) => (sort ?? "").Trim().ToLowerInvariant() switch
        {
            "updated" or "latest" => "updated",
            "name" => "name",
            _ => "popular"
        };

        internal static string NormalizeOnly(string? only) => (only ?? "").Trim().ToLowerInvariant() switch
        {
            "installed" => "installed",
            "uninstalled" => "uninstalled",
            _ => "all"
        };

        /// <summary>Keys (<c>source|modId</c>) of mods installed through the market.</summary>
        private static HashSet<string> InstalledMarketKeys() =>
            GetInstalledMarketMods()
                .Select(mod => $"{mod.Source}|{mod.ModId}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // ------------------------------------------------------------------ install / update / remove

        /// <summary>Queue an install; returns immediately so the caller is never blocked.</summary>
        internal static bool StartInstall(string source, string modId, string? fileId, out string message)
        {
            if (!Enabled)
            {
                message = "mod 市场未启用（Smapi.Enabled 或 ModMarket.Enabled=false）。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(modId))
            {
                message = "用法：mods install <Nexus|CurseForge>:<modId>。";
                return false;
            }

            string normalizedSource = SmapiModMarketApi.NormalizeSource(source);
            if (normalizedSource.Length == 0)
            {
                message = $"不支持的 mod 来源 '{source}'（可用：Nexus、CurseForge）。";
                return false;
            }

            bool keyMissing = normalizedSource == "Nexus" && NexusApiKey.Length == 0;
            if (keyMissing)
            {
                message = "未配置 NexusMods API Key（免费 Key 即可）：先在 Web 面板或 config.json → ModMarket 填写；实际下载会自动用内置浏览器模拟点击完成，无需 Premium。";
                return false;
            }

            if (!TryBeginJob($"读取 {normalizedSource}:{modId}"))
            {
                message = "已有安装/更新任务正在进行，请稍后用 mods market 查看进度。";
                return false;
            }

            Task.Run(() =>
            {
                string result;
                try
                {
                    result = InstallCore(normalizedSource, modId.Trim(), string.IsNullOrWhiteSpace(fileId) ? null : fileId!.Trim(), depth: 0);
                }
                catch (Exception ex)
                {
                    result = $"安装失败：{ex.Message}";
                    Log.Error(Category, result);
                    Log.Debug(Category, ex.ToString());
                }

                EndJob(result);
            });

            message = $"已开始安装 {normalizedSource}:{modId}，完成后重启服务端生效（mods market 查看进度）。";
            return true;
        }

        /// <summary>
        /// Install one Nexus file from an <c>nxm://</c> link. The link's <c>key/expires</c> query authorizes
        /// the download through <c>download_link.json</c>, so free Nexus accounts work too.
        /// </summary>
        internal static bool StartInstallNxm(string nxmLink, out string message)
        {
            if (!Enabled)
            {
                message = "mod 市场未启用（Smapi.Enabled 或 ModMarket.Enabled=false）。";
                return false;
            }

            if (!TryParseNxmLink(nxmLink, out string modId, out string fileId, out string downloadQuery, out string? parseError))
            {
                message = parseError ?? "NXM 链接格式不正确。";
                return false;
            }

            if (NexusApiKey.Length == 0)
            {
                message = "NXM 安装需要免费的 Nexus API Key：先在 Web 面板或 config.json → ModMarket 填写。";
                return false;
            }

            if (!TryBeginJob($"读取 Nexus:{modId}"))
            {
                message = "已有安装/更新任务正在进行，请稍后用 mods market 查看进度。";
                return false;
            }

            Task.Run(() =>
            {
                string result;
                try
                {
                    result = InstallCore("Nexus", modId, fileId, depth: 0, nexusDownloadQuery: downloadQuery);
                }
                catch (Exception ex)
                {
                    result = $"安装失败：{ex.Message}";
                    Log.Error(Category, result);
                    Log.Debug(Category, ex.ToString());
                }

                EndJob(result);
            });

            message = $"已开始通过 NXM 安装 Nexus:{modId}（文件 {fileId}），完成后重启服务端生效。";
            return true;
        }

        /// <summary>Parse <c>nxm://stardewvalley/mods/{modId}/files/{fileId}?key=…&amp;expires=…</c>.</summary>
        internal static bool TryParseNxmLink(
            string? value,
            out string modId,
            out string fileId,
            out string downloadQuery,
            out string? error)
        {
            modId = "";
            fileId = "";
            downloadQuery = "";
            error = null;

            string text = (value ?? "").Trim().Trim('"', '\'');
            if (text.Length == 0)
            {
                error = "请粘贴 NXM 链接（在 N 网文件页点「Mod Manager Download」后复制）。";
                return false;
            }

            if (text.StartsWith("nxm%3A", StringComparison.OrdinalIgnoreCase))
                text = Uri.UnescapeDataString(text);
            text = text.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);

            if (!text.StartsWith("nxm://", StringComparison.OrdinalIgnoreCase))
            {
                error = "只支持 nxm:// 链接：在 N 网文件页点「Mod Manager Download」后复制，不要复制浏览器地址栏。";
                return false;
            }

            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
            {
                error = "NXM 链接格式不正确。";
                return false;
            }

            if (!string.Equals(uri.Host, "stardewvalley", StringComparison.OrdinalIgnoreCase))
            {
                error = $"NXM 链接对应游戏 '{uri.Host}'，不是 stardewvalley。";
                return false;
            }

            Match match = Regex.Match(uri.AbsolutePath, @"/mods/(\d+)/files/(\d+)$", RegexOptions.IgnoreCase);
            if (!match.Success)
            {
                error = "NXM 链接格式不正确，应包含 /mods/{modId}/files/{fileId}。";
                return false;
            }

            modId = match.Groups[1].Value;
            fileId = match.Groups[2].Value;
            downloadQuery = uri.Query;
            if (downloadQuery.Length == 0)
            {
                error = "NXM 链接没有授权参数：请在 N 网文件页点「Mod Manager Download」重新复制（链接应包含 key 和 expires）。";
                return false;
            }

            if (!HasQueryKey(downloadQuery, "key") || !HasQueryKey(downloadQuery, "expires"))
            {
                error = "NXM 链接缺少 key/expires 授权参数：请在 N 网文件页重新点「Mod Manager Download」复制完整链接。";
                return false;
            }

            return true;
        }

        private static bool HasQueryKey(string query, string key)
        {
            foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                string name = equals >= 0 ? pair[..equals] : pair;
                if (string.Equals(Uri.UnescapeDataString(name), key, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>Install a Nexus archive from a browser-generated signed CDN URL (no API key).</summary>
        internal static bool StartInstallUrl(string directUrl, out string message)
        {
            if (!Enabled)
            {
                message = "mod 市场未启用（Smapi.Enabled 或 ModMarket.Enabled=false）。";
                return false;
            }

            if (!TryValidateNexusDirectUrl(directUrl, out Uri? uri, out string? parseError))
            {
                message = parseError ?? "直链格式不正确。";
                return false;
            }

            string fileName = Uri.UnescapeDataString(Path.GetFileName(uri!.AbsolutePath));
            if (!TryBeginJob("下载 Nexus 直链"))
            {
                message = "已有安装/更新任务正在进行，请稍后用 mods market 查看进度。";
                return false;
            }

            string absoluteUrl = uri.AbsoluteUri;
            Task.Run(() =>
            {
                string result;
                try
                {
                    result = InstallCore("Nexus", "", fileId: null, depth: 0, directUrl: absoluteUrl, directFileName: fileName);
                }
                catch (Exception ex)
                {
                    result = $"安装失败：{ex.Message}";
                    Log.Error(Category, result);
                    Log.Debug(Category, ex.ToString());
                }

                EndJob(result);
            });

            message = $"已开始通过签名直链安装（{fileName}），完成后重启服务端生效。";
            return true;
        }

        private static readonly HashSet<string> SupportedArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".7z", ".rar"
        };

        /// <summary>Returns a normalized supported archive extension, or null.</summary>
        private static string? SupportedArchiveExtension(string? pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName))
                return null;
            string extension = Path.GetExtension(pathOrName);
            return SupportedArchiveExtensions.Contains(extension) ? extension.ToLowerInvariant() : null;
        }

        /// <summary>Picks the temporary/download extension from the file name or signed URL.</summary>
        private static string ResolveArchiveExtension(string? fileName, string? url)
        {
            string? fromName = SupportedArchiveExtension(fileName);
            if (fromName != null)
                return fromName;

            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                string? fromUrl = SupportedArchiveExtension(Uri.UnescapeDataString(uri.AbsolutePath));
                if (fromUrl != null)
                    return fromUrl;
            }

            return ".zip";
        }

        /// <summary>
        /// Validates a browser-generated Nexus CDN URL. This path only accepts Nexus hosts and
        /// signed .zip/.7z/.rar links, so it cannot be used to fetch arbitrary URLs.
        /// </summary>
        internal static bool TryValidateNexusDirectUrl(string? value, out Uri? uri, out string? error)
        {
            uri = null;
            error = null;
            string text = (value ?? "").Trim().Trim('"', '\'');
            if (text.Length == 0)
            {
                error = "请粘贴 Nexus 签名直链。";
                return false;
            }

            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed) ||
                !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                error = "直链必须是 https:// 地址。";
                return false;
            }

            string host = parsed.Host.ToLowerInvariant();
            bool allowedHost =
                host == "nexus-cdn.com" ||
                host.EndsWith(".nexus-cdn.com", StringComparison.OrdinalIgnoreCase) ||
                host == "files.nexusmods.com" ||
                host == "cf-files.nexusmods.com";
            if (!allowedHost)
            {
                error = $"不支持的直链域名 '{parsed.Host}'：只接受 Nexus CDN（nexus-cdn.com / files.nexusmods.com）。";
                return false;
            }

            string archiveName = Uri.UnescapeDataString(parsed.AbsolutePath);
            if (!SupportedArchiveExtensions.Contains(Path.GetExtension(archiveName)))
            {
                error = "直链文件必须是 .zip / .7z / .rar 压缩包。";
                return false;
            }

            if (!HasQueryKey(parsed.Query, "md5") ||
                !HasQueryKey(parsed.Query, "expires") ||
                !HasQueryKey(parsed.Query, "user_id"))
            {
                error = "直链缺少 md5/expires/user_id 签名参数：请在 N 网文件页右键「Download」选择「复制链接地址」。";
                return false;
            }

            uri = parsed;
            return true;
        }

        /// <summary>Queue an update for one mod (UniqueID/folder/name) or every installed market mod.</summary>
        internal static bool StartUpdate(string idOrAll, out string message)
        {
            if (!Enabled)
            {
                message = "mod 市场未启用。";
                return false;
            }

            bool all = string.IsNullOrWhiteSpace(idOrAll) || idOrAll.Equals("all", StringComparison.OrdinalIgnoreCase);
            List<InstalledMarketMod> targets = GetInstalledMarketMods();
            if (!all)
            {
                targets = targets.Where(item => Matches(item, idOrAll)).ToList();
                if (targets.Count == 0)
                {
                    message = $"没有找到通过市场安装的 mod '{idOrAll}'。";
                    return false;
                }
            }
            else if (targets.Count == 0)
            {
                message = "没有通过 mod 市场安装的 mod，无法检查更新。";
                return false;
            }

            if (!TryBeginJob(all ? "检查并更新全部 mod" : "更新 mod"))
            {
                message = "已有安装/更新任务正在进行。";
                return false;
            }

            Task.Run(() =>
            {
                var lines = new List<string>();
                try
                {
                    List<InstalledMarketMod> actualTargets = targets;
                    if (all)
                    {
                        // Network update check also runs on the background worker, never the
                        // simulation thread.
                        SetStage("检查更新", 0);
                        HashSet<string> pending = CheckUpdates(out _)
                            .Select(update => update.Folder)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        actualTargets = targets.Where(item => pending.Contains(item.Folder)).ToList();
                        if (actualTargets.Count == 0)
                        {
                            lines.Add("通过市场安装的 mod 已是最新。");
                            return;
                        }
                    }

                    for (int index = 0; index < actualTargets.Count; index++)
                    {
                        InstalledMarketMod target = actualTargets[index];
                        SetStage($"更新 {target.Name}", index * 100 / Math.Max(1, actualTargets.Count));
                        try
                        {
                            // Keyless CurseForge versions come from file labels, not semver.
                            string? onlyIfNewer = target.Source == "CurseForge" && CurseForgeApiKey.Length == 0
                                ? null
                                : target.InstalledVersion;
                            lines.Add(InstallCore(target.Source, target.ModId, fileId: null, depth: 0, onlyIfNewerThan: onlyIfNewer));
                        }
                        catch (Exception ex)
                        {
                            lines.Add($"{target.Name}：更新失败（{ex.Message}）");
                        }
                    }
                }
                finally
                {
                    EndJob(string.Join("；", lines));
                }
            });

            message = all
                ? $"已开始检查并更新 {targets.Count} 个市场 mod，完成后重启服务端生效。"
                : $"已开始更新 {targets.Count} 个 mod，完成后重启服务端生效。";
            return true;
        }

        /// <summary>Permanently delete a mod folder (loaded or only on disk). A restart frees its memory.</summary>
        internal static bool RemoveMod(string idOrName, out string message)
        {
            if (!Enabled)
            {
                message = "mod 市场未启用。";
                return false;
            }

            SmapiModInfo? mod = SmapiModManager.Snapshot().FirstOrDefault(candidate =>
                string.Equals(candidate.Id, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Name, idOrName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Folder, idOrName, StringComparison.OrdinalIgnoreCase));

            string? path = mod?.DirectoryPath;
            string display = string.IsNullOrWhiteSpace(mod?.Name) ? idOrName : mod!.Name;
            if (path == null || !Directory.Exists(path))
                path = FindModDirectoryOnDisk(idOrName, out display);

            if (path == null)
            {
                message = $"没有找到 mod '{idOrName}'。";
                return false;
            }

            if (!TryBeginMutation(out string mutationError))
            {
                message = mutationError;
                return false;
            }

            try
            {
                string folder = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
                Directory.Delete(path, recursive: true);
                SmapiModManager.InvalidateSnapshot();
                MarkRestartPending();
                message = $"已永久删除 '{display}'（mods/{folder}），重启服务端后从内存移除。";
                Log.Info(Category, message);
                return true;
            }
            catch (Exception ex)
            {
                message = $"删除失败：{ex.Message}";
                return false;
            }
            finally
            {
                EndMutation();
            }
        }

        internal static bool TryBeginMutation(out string error)
        {
            lock (Sync)
            {
                if (_busy)
                {
                    error = "已有安装/更新任务正在进行，请稍后再试。";
                    return false;
                }
                _mutationCount++;
                error = "";
                return true;
            }
        }

        internal static void EndMutation()
        {
            lock (Sync)
                _mutationCount = Math.Max(0, _mutationCount - 1);
        }

        /// <summary>Locate a mod folder on disk when the in-memory snapshot no longer knows it.</summary>
        private static string? FindModDirectoryOnDisk(string idOrName, out string display)
        {
            display = idOrName;
            try
            {
                foreach (string directory in Directory.GetDirectories(ModsRoot))
                {
                    string folder = Path.GetFileName(directory);
                    if (folder.Equals(IncomingFolder, StringComparison.OrdinalIgnoreCase) ||
                        folder.Equals(TrashFolderName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (folder.Equals(idOrName, StringComparison.OrdinalIgnoreCase) ||
                        folder.TrimStart('.').Equals(idOrName.TrimStart('.'), StringComparison.OrdinalIgnoreCase))
                        return directory;

                    string manifest = Path.Combine(directory, "manifest.json");
                    if (!File.Exists(manifest))
                        continue;

                    try
                    {
                        JsonNode? node = JsonNode.Parse(File.ReadAllText(manifest));
                        string? uniqueId = SmapiModMarketApi.Text(node?["UniqueID"]);
                        string? name = SmapiModMarketApi.Text(node?["Name"]);
                        if (string.Equals(uniqueId, idOrName, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name, idOrName, StringComparison.OrdinalIgnoreCase))
                        {
                            display = name ?? folder;
                            return directory;
                        }
                    }
                    catch
                    {
                        // A broken manifest can still be matched by folder name above.
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(Category, $"扫描 mod 目录失败：{ex.Message}");
            }

            return null;
        }

        // ------------------------------------------------------------------ update check

        /// <summary>Compare installed market mods against their source; no downloads.</summary>
        internal static IReadOnlyList<ModMarketUpdate> CheckUpdates(out IReadOnlyList<string> errors)
        {
            var errorList = new List<string>();
            var updates = new List<ModMarketUpdate>();
            List<InstalledMarketMod> installed = GetInstalledMarketMods();

            foreach (InstalledMarketMod mod in installed)
            {
                IReadOnlyList<ModMarketFile> files = SmapiModMarketApi.ListFiles(mod.Source, mod.ModId, out string? error);
                if (error != null)
                {
                    errorList.Add($"{mod.Name}：{error}");
                    continue;
                }

                ModMarketFile? latest = files.FirstOrDefault();
                if (latest == null)
                    continue;

                string latestVersion = string.IsNullOrWhiteSpace(latest.Version) ? latest.FileName : latest.Version;

                // File-id comparison works for keyless CurseForge too (its version labels aren't semver).
                bool newer = !string.IsNullOrWhiteSpace(mod.FileId) && !string.IsNullOrWhiteSpace(latest.FileId)
                    ? !string.Equals(mod.FileId, latest.FileId, StringComparison.Ordinal)
                    : PluginVersion.Compare(latestVersion, mod.InstalledVersion) > 0;
                if (!newer)
                    continue;

                updates.Add(new ModMarketUpdate
                {
                    ModId = mod.ModId,
                    Source = mod.Source,
                    Name = mod.Name,
                    Folder = mod.Folder,
                    InstalledVersion = mod.InstalledVersion,
                    LatestVersion = latestVersion,
                    FileId = latest.FileId,
                    PageUrl = $"https://www.nexusmods.com/stardewvalley/mods/{mod.ModId}"
                });
            }

            errors = errorList;
            lock (Sync)
            {
                _updates = updates;
                _lastCheckUtc = DateTime.UtcNow;
                _lastCheckSummary = updates.Count == 0
                    ? $"已检查 {installed.Count} 个市场 mod，全部为最新。" +
                      (errorList.Count > 0 ? $"（{errorList.Count} 个来源报错）" : "")
                    : $"{updates.Count} 个 mod 有新版本。";

                if (errorList.Count > 0)
                    _lastCheckSummary += " " + string.Join("；", errorList.Take(3));
            }

            return updates;
        }

        /// <summary>Timer entry point; checks at most once per configured interval.</summary>
        internal static void Tick(long nowMs)
        {
            // The Forge and Nexus catalogues sync automatically even when the update checker is disabled.
            SmapiForgeCatalog.Tick(nowMs);
            SmapiNexusCatalog.Tick(nowMs);

            if (!Enabled)
                return;

            int hours = Config.UpdateCheckHours;
            if (hours <= 0)
                return;

            long intervalMs = hours * 3600_000L;
            if (nowMs - _lastCheckMs < intervalMs)
                return;
            _lastCheckMs = nowMs;

            if (GetInstalledMarketMods().Count == 0)
            {
                lock (Sync)
                {
                    _updates = Array.Empty<ModMarketUpdate>();
                    _lastCheckUtc = DateTime.UtcNow;
                    _lastCheckSummary = "还没有通过市场安装的 mod。";
                }
                return;
            }

            lock (Sync)
            {
                if (_checkRunning)
                    return;
                _checkRunning = true;
            }

            Task.Run(() =>
            {
                try
                {
                    IReadOnlyList<ModMarketUpdate> updates = CheckUpdates(out IReadOnlyList<string> errors);
                    if (updates.Count > 0)
                        Log.Warn(Category, $"mod 市场：{updates.Count} 个 mod 有新版本（mods update all 一键更新）。");
                    else
                        Log.Info(Category, "mod 市场：已安装的市场 mod 均为最新。");
                    foreach (string error in errors.Take(3))
                        Log.Debug(Category, "mod 市场检查：" + error);
                }
                catch (Exception ex)
                {
                    Log.Warn(Category, "mod 市场检查更新失败：" + ex.Message);
                }
                finally
                {
                    lock (Sync)
                        _checkRunning = false;
                }
            });
        }

        // ------------------------------------------------------------------ install core

        private static string InstallCore(
            string source,
            string modId,
            string? fileId,
            int depth,
            string? onlyIfNewerThan = null,
            string? nexusDownloadQuery = null,
            string? directUrl = null,
            string? directFileName = null)
        {
            string normalized = SmapiModMarketApi.NormalizeSource(source);
            if (normalized.Length == 0)
                throw new InvalidOperationException($"不支持的 mod 来源 '{source}'。");

            ModMarketEntry entry;
            ModMarketFile file;
            string latestVersion;
            string downloadUrl;

            if (!string.IsNullOrWhiteSpace(directUrl))
            {
                string fileName = string.IsNullOrWhiteSpace(directFileName)
                    ? Uri.UnescapeDataString(Path.GetFileName(new Uri(directUrl).AbsolutePath))
                    : directFileName!;
                entry = new ModMarketEntry { Source = normalized, ModId = modId, Name = fileName };
                file = new ModMarketFile { FileName = fileName, Version = "" };
                latestVersion = "";
                downloadUrl = directUrl!;
                SetStage($"使用签名直链：{fileName}", 10);
            }
            else
            {
                SetStage("获取 mod 信息", 0);
                ModMarketEntry? fetched = SmapiModMarketApi.GetMod(normalized, modId, out string? error);
                if (error != null)
                    throw new InvalidOperationException(error);
                entry = fetched ?? new ModMarketEntry { Source = normalized, ModId = modId, Name = modId };

                SetStage($"获取文件列表：{entry.Name}", 5);
                IReadOnlyList<ModMarketFile> files = SmapiModMarketApi.ListFiles(normalized, modId, out error);
                if (error != null)
                    throw new InvalidOperationException(error);

                ModMarketFile? selected = string.IsNullOrWhiteSpace(fileId)
                    ? files.FirstOrDefault()
                    : files.FirstOrDefault(candidate => string.Equals(candidate.FileId, fileId, StringComparison.OrdinalIgnoreCase));
                if (selected == null)
                    throw new InvalidOperationException("没有可下载的文件（或指定的 fileId 不存在）。");
                file = selected;

                latestVersion = string.IsNullOrWhiteSpace(file.Version) ? file.FileName : file.Version;
                if (!string.IsNullOrWhiteSpace(onlyIfNewerThan) && PluginVersion.Compare(latestVersion, onlyIfNewerThan) <= 0)
                    return $"{entry.Name} 已是最新（{onlyIfNewerThan}）。";

                SetStage($"解析下载地址：{entry.Name}", 10);
                string? resolved = SmapiModMarketApi.ResolveDownloadUrl(
                    normalized, modId, file.FileId, entry.PageUrl, file.FileName, out error, nexusDownloadQuery);
                if (resolved == null && normalized == "Nexus" && !string.IsNullOrWhiteSpace(file.FileId))
                    resolved = TryResolveNexusViaBrowser(modId, file.FileId, file.FileName, entry.Name, error, out error);
                if (resolved == null)
                    throw new InvalidOperationException(error ?? "没有可用的下载地址。");
                downloadUrl = resolved;
            }

            string archiveExtension = ResolveArchiveExtension(file.FileName, downloadUrl);
            string archive = Path.Combine(Path.GetTempPath(), "vrs-mod-" + Guid.NewGuid().ToString("N") + archiveExtension);
            try
            {
                SetStage($"下载 {entry.Name}", 15);
                DownloadArchive(downloadUrl, archive);

                string workRoot = Path.Combine(ModsRoot, IncomingFolder, Guid.NewGuid().ToString("N"));
                try
                {
                    SetStage("解压", 70);
                    ExtractArchive(archive, workRoot);
                    string? modRoot = FindModRoot(workRoot);
                    if (modRoot == null)
                        throw new InvalidOperationException("压缩包里没有找到 manifest.json，无法确认这是 SMAPI mod。");

                    ModManifestInfo manifest = ReadManifest(modRoot);
                    if (string.IsNullOrWhiteSpace(manifest.UniqueId))
                        throw new InvalidOperationException("manifest.json 缺少 UniqueID。");

                    // Dependencies first (best effort): only required ids, at most two levels deep.
                    var dependencies = new List<string>();
                    if (depth < 2)
                    {
                        HashSet<string> installed = InstalledUniqueIds();
                        foreach (string dependencyId in manifest.RequiredDependencies)
                        {
                            if (installed.Contains(dependencyId))
                                continue;

                            SetStage($"安装依赖 {dependencyId}", 75);
                            string? dependencyResult = TryInstallDependency(dependencyId, depth + 1);
                            dependencies.Add(dependencyResult ?? $"{dependencyId}：未找到");
                        }
                    }

                    SetStage($"安装 {manifest.Name}", 85);
                    string targetFolder = ResolveTargetFolder(manifest, Path.GetFileName(modRoot));
                    string targetPath = Path.Combine(ModsRoot, targetFolder);

                    // Reinstalling/updating a mod must not reset the operator's settings: keep the
                    // existing config.json (e.g. Tractor Mod's CanSummonWithoutGarage, required on a
                    // dedicated server) and put it back into the freshly extracted folder.
                    byte[]? preservedConfig = null;
                    if (Directory.Exists(targetPath))
                    {
                        string existingConfig = Path.Combine(targetPath, "config.json");
                        if (File.Exists(existingConfig))
                        {
                            try
                            {
                                preservedConfig = File.ReadAllBytes(existingConfig);
                            }
                            catch (Exception ex)
                            {
                                Log.Warn(Category, $"读取 {targetFolder}/config.json 失败，将按新版本默认配置安装：{ex.Message}");
                            }
                        }
                    }

                    if (Directory.Exists(targetPath))
                        MoveToTrash(targetPath);
                    if (Directory.Exists(targetPath))
                    {
                        targetFolder += "-" + Guid.NewGuid().ToString("N")[..6];
                        targetPath = Path.Combine(ModsRoot, targetFolder);
                    }

                    Directory.CreateDirectory(ModsRoot);
                    Directory.Move(modRoot, targetPath);

                    bool configRestored = false;
                    if (preservedConfig != null)
                    {
                        try
                        {
                            File.WriteAllBytes(Path.Combine(targetPath, "config.json"), preservedConfig);
                            configRestored = true;
                        }
                        catch (Exception ex)
                        {
                            Log.Warn(Category, $"恢复 {targetFolder}/config.json 失败：{ex.Message}");
                        }
                    }

                    WriteInstallInfo(targetPath, normalized, modId, file.FileId, latestVersion);

                    SmapiModManager.InvalidateSnapshot();
                    MarkRestartPending();
                    var summary = new StringBuilder();
                    string versionLabel = string.IsNullOrWhiteSpace(latestVersion) ? "" : $" v{latestVersion}";
                    string identity = string.IsNullOrWhiteSpace(modId) ? normalized : $"{normalized}:{modId}";
                    summary.Append($"已安装 {manifest.Name}（{identity}{versionLabel}）到 mods/{targetFolder}，重启后生效。");
                    if (configRestored)
                        summary.Append(" 已保留原有 config.json。");
                    if (dependencies.Count > 0)
                        summary.Append(" 依赖：" + string.Join("、", dependencies) + "。");
                    return summary.ToString();
                }
                finally
                {
                    TryDeleteDirectory(workRoot);
                }
            }
            finally
            {
                TryDeleteFile(archive);
            }
        }

        /// <summary>
        /// FireSVM-style fallback: open the Nexus file page in the built-in WebView2 browser,
        /// click “Manual/Slow download” and capture the signed CDN link (no Premium required).
        /// </summary>
        private static string? TryResolveNexusViaBrowser(
            string modId,
            string fileId,
            string managedFileName,
            string modName,
            string? apiError,
            out string? error)
        {
            error = apiError;
            if (!NexusWebBrowser.IsRuntimeAvailable(out _))
            {
                error = (apiError != null ? apiError + "；" : "") +
                        "自动模拟点击需要 Microsoft Edge WebView2 Runtime（Windows 10/11 通常已自带；Server Core 请安装 WebView2 Runtime，或继续用 NXM / 签名直链安装）。";
                return null;
            }

            SetStage($"启动 Nexus 内置浏览器：{modName}", 12);
            try
            {
                string signedUrl = NexusWebBrowser.Instance.ResolveManualDownloadUrl(
                    modId,
                    fileId,
                    stage => SetStage($"Nexus 浏览器：{stage}", -1));
                string fileName = NexusManualDownloadLink.ResolveDownloadFileName(signedUrl, managedFileName);
                if (!NexusManualDownloadLink.IsCompressedFileName(fileName))
                {
                    error = $"Nexus 内置浏览器返回的文件不是压缩包（{fileName}），无法自动安装。";
                    return null;
                }
                if (SupportedArchiveExtension(fileName) == null)
                {
                    error = $"Nexus 内置浏览器返回的是 {fileName}，目前只支持自动安装 .zip / .7z / .rar；请手动下载解压或用 NXM 安装。";
                    return null;
                }

                Log.Info(Category, $"Nexus 内置浏览器已获取签名直链：{fileName}");
                error = null;
                return signedUrl;
            }
            catch (Exception ex)
            {
                error = (apiError != null ? apiError + "；" : "") + "内置浏览器自动下载失败：" + ex.Message;
                Log.Warn(Category, error);
                return null;
            }
        }

        private static string? TryInstallDependency(string uniqueId, int depth)
        {
            var errors = new List<string>();
            foreach (string source in new[] { "CurseForge", "Nexus" })
            {
                // CurseForge works keyless through the bundled catalogue; only Nexus needs a key.
                bool configured = source == "Nexus" ? NexusApiKey.Length > 0 : Config.Enabled;
                if (!configured)
                {
                    if (source == "Nexus")
                        errors.Add("Nexus：未配置 API Key");
                    continue;
                }

                if (source == "CurseForge" && KnownDependencyModIds.TryGetValue(uniqueId, out string? mapped))
                {
                    try
                    {
                        string result = InstallCore(source, mapped, fileId: null, depth, onlyIfNewerThan: null);
                        if (result.Contains("已安装", StringComparison.Ordinal))
                            return $"{uniqueId} ← CurseForge:{mapped}";
                    }
                    catch
                    {
                        // Fall through to a name search.
                    }
                }

                foreach (string term in DependencySearchTerms(uniqueId))
                {
                    IReadOnlyList<ModMarketEntry> candidates = SmapiModMarketApi.Search(source, term, 3, out string? error);
                    if (error != null)
                    {
                        errors.Add($"{source}：{error}");
                        break;
                    }

                    foreach (ModMarketEntry candidate in candidates.Take(3))
                    {
                        try
                        {
                            string result = InstallCore(source, candidate.ModId, fileId: null, depth, onlyIfNewerThan: null);
                            if (result.Contains("已安装", StringComparison.Ordinal))
                                return $"{uniqueId} ← {candidate.Name}";
                        }
                        catch
                        {
                            // Try the next candidate; dependencies are best effort.
                        }
                    }

                    if (candidates.Count > 0)
                        break;
                }
            }

            if (errors.Count > 0)
                Log.Debug(Category, $"依赖 {uniqueId} 未自动安装：{string.Join("；", errors.Take(2))}");
            return null;
        }

        /// <summary>Common framework unique ids whose CurseForge project is known.</summary>
        private static readonly Dictionary<string, string> KnownDependencyModIds = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Pathoschild.ContentPatcher"] = "309243",
            ["spacechase0.SpaceCore"] = "867152",
            ["spacechase0.JsonAssets"] = "867749",
            ["PeacefulEnd.FashionSense"] = "870933",
            ["PeacefulEnd.AlternativeTextures"] = "870938",
            ["PeacefulEnd.CustomCompanions"] = "870939"
        };

        /// <summary>Search terms for a unique id: the full id, its last segment, and a spaced variant.</summary>
        private static IEnumerable<string> DependencySearchTerms(string uniqueId)
        {
            yield return uniqueId;

            string last = uniqueId.Contains('.') ? uniqueId[(uniqueId.LastIndexOf('.') + 1)..] : uniqueId;
            if (last.Length == 0)
                yield break;

            var words = new List<string>();
            var current = new StringBuilder();
            foreach (char c in last)
            {
                if (char.IsUpper(c) && current.Length > 0)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
                current.Append(c);
            }
            if (current.Length > 0)
                words.Add(current.ToString());

            string spaced = string.Join(' ', words);
            if (!string.Equals(spaced, uniqueId, StringComparison.OrdinalIgnoreCase))
                yield return spaced;
        }

        private static void DownloadArchive(string url, string targetPath)
        {
            int maxMb = Math.Clamp(Config.MaxDownloadMB, 1, 4096);
            long maxBytes = Math.Min(MaxArchiveBytes, maxMb * 1024L * 1024L);

            // CurseForge hosts share the same paths; fall back to the other official edges on failure.
            IReadOnlyList<string> mirrors = HttpDownloader.GetMirrorUrls(url);

            var options = new DownloadOptions
            {
                MaxBytes = maxBytes,
                Parallelism = 4,
                Progress = progress =>
                {
                    int percent = 15;
                    if (progress.TotalBytes is long total && total > 0)
                        percent = 15 + (int)Math.Min(50, 50 * progress.BytesReceived / total);

                    string speed = progress.BytesPerSecond >= 1024 * 1024
                        ? $"{progress.BytesPerSecond / 1024 / 1024:F1} MB/s"
                        : $"{progress.BytesPerSecond / 1024:F0} KB/s";
                    SetStage($"下载中 {percent - 15}%（{speed}）", percent);
                }
            };

            HttpDownloader.DownloadToFile(mirrors, targetPath, options, out _);
        }

        private enum ArchiveKind
        {
            Unknown,
            Zip,
            SevenZip,
            Rar
        }

        private static void ExtractArchive(string archivePath, string targetDirectory)
        {
            Directory.CreateDirectory(targetDirectory);
            string root = Path.GetFullPath(targetDirectory)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            switch (DetectArchiveKind(archivePath))
            {
                case ArchiveKind.Zip:
                    ExtractZipArchive(archivePath, targetDirectory, root);
                    break;
                case ArchiveKind.SevenZip:
                case ArchiveKind.Rar:
                    ExtractSharpCompressArchive(archivePath, targetDirectory, root);
                    break;
                default:
                    throw new InvalidOperationException("不支持的压缩格式：仅支持 .zip / .7z / .rar 压缩包。");
            }
        }

        private static ArchiveKind DetectArchiveKind(string archivePath)
        {
            try
            {
                using FileStream stream = File.OpenRead(archivePath);
                byte[] magic = new byte[8];
                int read = stream.Read(magic, 0, magic.Length);

                if (read >= 4 && magic[0] == 0x50 && magic[1] == 0x4B &&
                    ((magic[2] == 0x03 && magic[3] == 0x04) ||
                     (magic[2] == 0x05 && magic[3] == 0x06) ||
                     (magic[2] == 0x07 && magic[3] == 0x08)))
                {
                    return ArchiveKind.Zip;
                }

                if (read >= 6 && magic[0] == 0x37 && magic[1] == 0x7A && magic[2] == 0xBC &&
                    magic[3] == 0xAF && magic[4] == 0x27 && magic[5] == 0x1C)
                {
                    return ArchiveKind.SevenZip;
                }

                // RAR4 (Rar!\x1a\x07\x00) and RAR5 (Rar!\x1a\x07\x01\x00) share the first 7 bytes.
                if (read >= 7 && magic[0] == 0x52 && magic[1] == 0x61 && magic[2] == 0x72 &&
                    magic[3] == 0x21 && magic[4] == 0x1A && magic[5] == 0x07)
                {
                    return ArchiveKind.Rar;
                }
            }
            catch
            {
                // Fall back to the file extension below.
            }

            return Path.GetExtension(archivePath).ToLowerInvariant() switch
            {
                ".zip" => ArchiveKind.Zip,
                ".7z" => ArchiveKind.SevenZip,
                ".rar" => ArchiveKind.Rar,
                _ => ArchiveKind.Unknown
            };
        }

        private static string ResolveExtractionPath(string targetDirectory, string root, string relative)
        {
            if (relative.Contains(':') ||
                relative.Split('/').Any(segment => segment is "." or ".."))
            {
                throw new InvalidOperationException($"压缩包包含非法路径：{relative}");
            }
            string fullPath = Path.GetFullPath(Path.Combine(targetDirectory, relative));
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"压缩包包含越界路径：{relative}");
            return fullPath;
        }

        private static void CopyWithExtractionLimit(Stream input, Stream output, ref long extractedBytes)
        {
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                extractedBytes += read;
                if (extractedBytes > MaxExtractedBytes)
                    throw new InvalidOperationException("压缩包解压后体积超过限制（2GB），已中止解压。");
                output.Write(buffer, 0, read);
            }
        }

        private static void ExtractZipArchive(string archivePath, string targetDirectory, string root)
        {
            using ZipArchive zip = ZipFile.OpenRead(archivePath);
            if (zip.Entries.Count > MaxArchiveEntries)
                throw new InvalidOperationException($"压缩包条目数过多（{zip.Entries.Count}），已拒绝解压。");
            long extractedBytes = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                string relative = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (relative.Length == 0)
                    continue;

                string fullPath = ResolveExtractionPath(targetDirectory, root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? targetDirectory);
                using Stream entryStream = entry.Open();
                using FileStream output = new(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
                CopyWithExtractionLimit(entryStream, output, ref extractedBytes);
            }
        }

        private static void ExtractSharpCompressArchive(string archivePath, string targetDirectory, string root)
        {
            using FileStream input = File.OpenRead(archivePath);
            using SharpCompress.Readers.IReader reader = SharpCompress.Readers.ReaderFactory.Open(
                input,
                new SharpCompress.Readers.ReaderOptions { LeaveStreamOpen = true });

            long extractedBytes = 0;
            int entries = 0;
            while (reader.MoveToNextEntry())
            {
                if (reader.Entry.IsDirectory)
                    continue;

                if (++entries > MaxArchiveEntries)
                    throw new InvalidOperationException($"压缩包条目数过多（超过 {MaxArchiveEntries}），已拒绝解压。");

                string key = reader.Entry.Key ?? "";
                string relative = key.Replace('\\', '/').TrimStart('/');
                if (relative.Length == 0)
                    continue;

                string fullPath = ResolveExtractionPath(targetDirectory, root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? targetDirectory);
                using Stream entryStream = reader.OpenEntryStream();
                using FileStream output = new(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
                CopyWithExtractionLimit(entryStream, output, ref extractedBytes);
            }
        }

        /// <summary>Shallowest directory that contains a <c>manifest.json</c>.</summary>
        private static string? FindModRoot(string extractionRoot)
        {
            string? best = null;
            int bestDepth = int.MaxValue;

            foreach (string manifest in Directory.EnumerateFiles(extractionRoot, "manifest.json", SearchOption.AllDirectories))
            {
                string directory = Path.GetDirectoryName(manifest) ?? extractionRoot;
                int depth = directory
                    .Substring(extractionRoot.Length)
                    .Count(character => character == Path.DirectorySeparatorChar);
                if (depth < bestDepth)
                {
                    bestDepth = depth;
                    best = directory;
                }
            }

            return best;
        }

        private static ModManifestInfo ReadManifest(string modDirectory)
        {
            string path = Path.Combine(modDirectory, "manifest.json");
            JsonNode? node = JsonNode.Parse(
                File.ReadAllText(path),
                nodeOptions: null,
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });

            var required = new List<string>();
            if (node?["Dependencies"] is JsonArray dependencies)
            {
                foreach (JsonNode? dependency in dependencies)
                {
                    if (dependency is JsonValue value && value.TryGetValue<string>(out string? id))
                    {
                        if (!string.IsNullOrWhiteSpace(id))
                            required.Add(id.Trim());
                        continue;
                    }

                    string? uniqueId = SmapiModMarketApi.Text(dependency?["UniqueID"]);
                    string? requiredText = SmapiModMarketApi.Text(dependency?["IsRequired"]);
                    bool isRequired = requiredText == null || requiredText.Equals("true", StringComparison.OrdinalIgnoreCase);
                    if (isRequired && !string.IsNullOrWhiteSpace(uniqueId))
                        required.Add(uniqueId.Trim());
                }
            }

            return new ModManifestInfo
            {
                UniqueId = SmapiModMarketApi.Text(node?["UniqueID"]) ?? "",
                Name = SmapiModMarketApi.Text(node?["Name"]) ?? "",
                Version = SmapiModMarketApi.Text(node?["Version"]) ?? "",
                RequiredDependencies = required
            };
        }

        private static string ResolveTargetFolder(ModManifestInfo manifest, string fallback)
        {
            string name = !string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Name : fallback;
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');

            name = name.Trim().TrimEnd('.');
            return name.Length == 0 ? "Mod" : name;
        }

        private static void WriteInstallInfo(string modDirectory, string source, string modId, string fileId, string version)
        {
            try
            {
                var info = new JsonObject
                {
                    ["source"] = source,
                    ["modId"] = modId,
                    ["fileId"] = fileId,
                    ["version"] = version,
                    ["installedAtUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                };
                File.WriteAllText(
                    Path.Combine(modDirectory, InstallInfoFile),
                    info.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Log.Debug(Category, $"写入 {InstallInfoFile} 失败：{ex.Message}");
            }
        }

        internal static InstalledMarketMod? ReadInstallInfo(string modDirectory)
        {
            try
            {
                string path = Path.Combine(modDirectory, InstallInfoFile);
                if (!File.Exists(path))
                    return null;

                JsonNode? node = JsonNode.Parse(File.ReadAllText(path));
                string? source = SmapiModMarketApi.Text(node?["source"]);
                string? modId = SmapiModMarketApi.Text(node?["modId"]);
                string? version = SmapiModMarketApi.Text(node?["version"]);
                if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(modId))
                    return null;

                return new InstalledMarketMod
                {
                    Source = source!,
                    ModId = modId!,
                    FileId = SmapiModMarketApi.Text(node?["fileId"]) ?? "",
                    InstalledVersion = version ?? "",
                    Folder = Path.GetFileName(modDirectory.TrimEnd(Path.DirectorySeparatorChar)),
                    DirectoryPath = modDirectory,
                    Name = Path.GetFileName(modDirectory.TrimEnd(Path.DirectorySeparatorChar))
                };
            }
            catch
            {
                return null;
            }
        }

        internal static List<InstalledMarketMod> GetInstalledMarketMods()
        {
            var result = new List<InstalledMarketMod>();
            if (string.IsNullOrWhiteSpace(ModsRoot) || !Directory.Exists(ModsRoot))
                return result;

            foreach (InstalledMarketMod info in SmapiModManager.Snapshot()
                         .Select(mod => ReadInstallInfo(mod.DirectoryPath))
                         .Where(info => info != null)
                         .Select(info => info!)
                         .Where(info => !string.IsNullOrWhiteSpace(info.ModId)))
            {
                SmapiModInfo? mod = SmapiModManager.Snapshot()
                    .FirstOrDefault(candidate => string.Equals(candidate.DirectoryPath, info.DirectoryPath, StringComparison.OrdinalIgnoreCase));
                result.Add(new InstalledMarketMod
                {
                    Source = info.Source,
                    ModId = info.ModId,
                    FileId = info.FileId,
                    InstalledVersion = string.IsNullOrWhiteSpace(mod?.Version) ? info.InstalledVersion : mod!.Version,
                    Folder = info.Folder,
                    DirectoryPath = info.DirectoryPath,
                    Name = mod?.Name ?? info.Name
                });
            }

            return result;
        }

        private static bool Matches(InstalledMarketMod mod, string text) =>
            string.Equals(mod.Folder, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mod.Name, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mod.ModId, text, StringComparison.OrdinalIgnoreCase);

        /// <summary>UniqueIDs of every mod folder currently on disk (disabled folders included).</summary>
        private static HashSet<string> InstalledUniqueIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string directory in Directory.GetDirectories(ModsRoot))
                {
                    string name = Path.GetFileName(directory);
                    if (name is "." or ".." || name == IncomingFolder || name == Config.TrashDirectory)
                        continue;

                    string manifest = Path.Combine(directory, "manifest.json");
                    if (!File.Exists(manifest))
                        continue;

                    try
                    {
                        JsonNode? node = JsonNode.Parse(File.ReadAllText(manifest));
                        string? id = SmapiModMarketApi.Text(node?["UniqueID"]);
                        if (!string.IsNullOrWhiteSpace(id))
                            ids.Add(id.Trim());
                    }
                    catch
                    {
                        // A broken manifest can't satisfy a dependency.
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(Category, $"扫描已安装 mod 失败：{ex.Message}");
            }
            return ids;
        }

        private static string MoveToTrash(string directoryPath)
        {
            string modsRoot = Path.GetFullPath(ModsRoot);
            string name = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar));
            string? modId = null;
            string? source = null;
            try
            {
                name = ReadManifest(directoryPath).Name;
            }
            catch
            {
                // Keep the folder name when the manifest is unreadable.
            }

            try
            {
                InstalledMarketMod? info = ReadInstallInfo(directoryPath);
                modId = info?.ModId;
                source = info?.Source;
            }
            catch
            {
                // A missing .market.json just means the mod wasn't market-installed.
            }

            return SmapiModTrash.Move(modsRoot, TrashFolderName, directoryPath, "update", name, modId, source);
        }

        // ------------------------------------------------------------------ job state

        private static bool TryBeginJob(string stage)
        {
            lock (Sync)
            {
                if (_busy || _mutationCount > 0)
                    return false;

                _busy = true;
                _stage = stage;
                _percent = 0;
                _message = stage;
                return true;
            }
        }

        private static void SetStage(string stage, int percent)
        {
            lock (Sync)
            {
                _stage = stage;
                if (percent >= 0)
                    _percent = Math.Clamp(percent, 0, 100);
                _message = stage;
            }
        }

        private static void EndJob(string message)
        {
            lock (Sync)
            {
                _busy = false;
                _stage = "";
                _percent = 100;
                _message = message;
            }

            Log.Info(Category, message);
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Temp folders are best effort.
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Temp files are best effort.
            }
        }

        private sealed class ModManifestInfo
        {
            public string UniqueId { get; init; } = "";
            public string Name { get; init; } = "";
            public string Version { get; init; } = "";
            public IReadOnlyList<string> RequiredDependencies { get; init; } = Array.Empty<string>();
        }
    }

    /// <summary>A mod folder that was installed through the market (has <c>.market.json</c>).</summary>
    internal sealed class InstalledMarketMod
    {
        public string Source { get; init; } = "";
        public string ModId { get; init; } = "";
        public string FileId { get; init; } = "";
        public string Name { get; init; } = "";
        public string Folder { get; init; } = "";
        public string DirectoryPath { get; init; } = "";
        public string InstalledVersion { get; init; } = "";
    }
}
