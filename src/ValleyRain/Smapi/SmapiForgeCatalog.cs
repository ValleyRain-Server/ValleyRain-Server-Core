using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ValleyRain.Smapi
{
    /// <summary>
    /// Automatically mirrors the CurseForge catalogue into a local cache so the dashboard can browse,
    /// search and paginate without hitting the API on every request. Requires a CurseForge API key
    /// (free); downloads themselves still work keyless through the public mirrors.
    /// </summary>
    internal static class SmapiForgeCatalog
    {
        private const string Category = "SMAPI";
        private const string CacheFolder = "data";
        private const string CacheFile = "forge-cache.json";
        private const int PageSize = 50;
        private const int TargetCount = 1000;
        private const int SyncHours = 6;
        private const long RetryAfterFailureMs = 10 * 60 * 1000;

        private static readonly object Sync = new();
        private static readonly List<ModMarketEntry> Entries = new();
        private static DateTime? _syncedAtUtc;
        private static DateTime? _lastAttemptUtc;
        private static bool _syncing;
        private static string _error = "";
        private static int _stagePercent;
        private static bool _loaded;
        private static long _lastTickMs = -60_000;
        private static string _source = "";
        private static string _sourceUrl = "";
        private static bool _pendingFirstSync;

        /// <summary>Where the current catalogue came from: <c>github</c>, <c>gitee</c> or <c>official</c>.</summary>
        internal static string Source
        {
            get { lock (Sync) return _source; }
        }

        /// <summary>The URL the catalogue was downloaded from (empty for the official API).</summary>
        internal static string SourceUrl
        {
            get { lock (Sync) return _sourceUrl; }
        }

        /// <summary>True when the published catalog exists but is still empty (first Actions run pending).</summary>
        internal static bool PendingFirstSync
        {
            get { lock (Sync) return _pendingFirstSync; }
        }

        internal static bool Syncing
        {
            get { lock (Sync) return _syncing; }
        }

        internal static DateTime? SyncedAtUtc
        {
            get { lock (Sync) return _syncedAtUtc; }
        }

        internal static string LastError
        {
            get { lock (Sync) return _error; }
        }

        internal static int Count
        {
            get { EnsureLoaded(); lock (Sync) return Entries.Count; }
        }

        internal static int StagePercent
        {
            get { lock (Sync) return _stagePercent; }
        }

        internal static int AutoSyncHours => SyncHours;

        private static string CachePath =>
            InstanceContext.Resolve(Path.Combine(CacheFolder, CacheFile));

        /// <summary>Starts a sync when the cache is missing or older than the refresh interval.</summary>
        internal static void Tick(long nowMs)
        {
            // The simulation calls this every tick; a minute is plenty for a 6-hour refresh.
            if (nowMs - _lastTickMs < 60_000)
                return;
            _lastTickMs = nowMs;

            EnsureLoaded();

            DateTime? lastAttempt;
            DateTime? syncedAt;
            int count;
            bool syncing;
            lock (Sync)
            {
                lastAttempt = _lastAttemptUtc;
                syncedAt = _syncedAtUtc;
                count = Entries.Count;
                syncing = _syncing;
            }

            if (syncing)
                return;

            if (lastAttempt != null && (DateTime.UtcNow - lastAttempt.Value).TotalMilliseconds < RetryAfterFailureMs && count == 0)
                return;

            bool stale = syncedAt == null || (DateTime.UtcNow - syncedAt.Value).TotalHours >= SyncHours;
            if (stale)
                StartSync();
        }

        /// <summary>Queue a background sync; safe to call repeatedly.</summary>
        internal static bool StartSync()
        {
            EnsureLoaded();
            string requested = (SmapiModMarket.Config.CatalogSource ?? "github").Trim().ToLowerInvariant();
            if (requested == "official" && SmapiModMarket.CurseForgeApiKey.Length == 0)
            {
                lock (Sync) _error = "线路「官方 API」需要 CurseForge API Key；请改选 GitHub / Gitee 线路，或在上面填写 Key。";
                return false;
            }

            lock (Sync)
            {
                if (_syncing)
                    return false;
                _syncing = true;
                _stagePercent = 0;
                _error = "";
                _pendingFirstSync = false;
                _lastAttemptUtc = DateTime.UtcNow;
            }

            Task.Run(SyncWorker);
            return true;
        }

        private static void SyncWorker()
        {
            string requested = (SmapiModMarket.Config.CatalogSource ?? "github").Trim().ToLowerInvariant();
            string error = "";
            string usedSource = requested;
            string usedUrl = "";

            try
            {
                List<ModMarketEntry>? collected = null;
                DateTime? syncedAt = null;
                bool pendingFirst = false;

                if (requested == "official")
                {
                    collected = FetchOfficial(out error, out syncedAt);
                }
                else
                {
                    var attemptErrors = new List<string>();
                    bool sawValidEmpty = false;
                    IReadOnlyList<(string Name, string Url)> ordered = HttpDownloader.RankMirrors(RemoteCandidates(requested));
                    foreach ((string name, string url) in ordered)
                    {
                        collected = TryDownload(url, out string urlError, out syncedAt, out bool valid);
                        if (valid && collected != null && collected.Count > 0)
                        {
                            usedSource = name;
                            usedUrl = url;
                            error = "";
                            break;
                        }

                        if (valid)
                        {
                            // A mirror may still serve an old empty placeholder (jsDelivr caches
                            // branch refs); keep trying the other lines instead of giving up.
                            sawValidEmpty = true;
                            usedSource = name;
                            usedUrl = url;
                            continue;
                        }

                        if (urlError.Length > 0)
                            attemptErrors.Add(urlError);
                    }

                    pendingFirst = sawValidEmpty;
                    collected = pendingFirst ? null : collected;

                    if (!pendingFirst && (collected == null || collected.Count == 0) &&
                        error.Length == 0 && attemptErrors.Count > 0)
                        error = string.Join("；", attemptErrors.Take(2));

                    // No published catalog reachable: fall back to the CurseForge API when a key exists.
                    if ((collected == null || collected.Count == 0) && !pendingFirst && SmapiModMarket.CurseForgeApiKey.Length > 0)
                    {
                        collected = FetchOfficial(out string officialError, out syncedAt);
                        if (collected != null && collected.Count > 0)
                        {
                            usedSource = "official";
                            usedUrl = "";
                            error = "";
                            pendingFirst = false;
                        }
                        else if (officialError.Length > 0)
                        {
                            error = error.Length > 0 ? $"{error}；{officialError}" : officialError;
                        }
                    }

                    lock (Sync) _pendingFirstSync = pendingFirst;
                }

                if (collected != null && collected.Count > 0)
                {
                    lock (Sync)
                    {
                        Entries.Clear();
                        Entries.AddRange(collected.OrderByDescending(entry => entry.Downloads));
                        _syncedAtUtc = syncedAt ?? DateTime.UtcNow;
                        _source = usedSource;
                        _sourceUrl = usedUrl;
                    }
                    Save();
                    Log.Info(Category, $"Forge 目录已同步：{collected.Count} 条（来源 {DescribeSource(usedSource)}，每 {SyncHours} 小时刷新）。");
                }
                else if (error.Length == 0 && !pendingFirst)
                {
                    error = "同步没有返回任何 mod。";
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Warn(Category, $"Forge 目录同步失败：{ex.Message}");
            }
            finally
            {
                lock (Sync)
                {
                    _syncing = false;
                    _stagePercent = 0;
                    _error = error;
                    if (usedUrl.Length > 0)
                    {
                        _source = usedSource;
                        _sourceUrl = usedUrl;
                    }
                }
            }
        }

        /// <summary>Candidate raw URLs for the chosen line, primary first.</summary>
        private static IEnumerable<(string Name, string Url)> RemoteCandidates(string requested)
        {
            var config = SmapiModMarket.Config;
            string github = config.CatalogGithubUrl ?? "";
            string gitee = config.CatalogGiteeUrl ?? "";

            if (requested == "gitee")
            {
                yield return ("gitee", gitee);
                foreach (string url in GithubMirrors(github))
                    yield return ("github", url);
            }
            else
            {
                foreach (string url in GithubMirrors(github))
                    yield return ("github", url);
                yield return ("gitee", gitee);
            }
        }

        /// <summary>
        /// GitHub raw plus China-friendly mirrors. raw.githubusercontent.com is often reset by
        /// middleboxes, so ghfast is tried first (it proxies the raw file live); jsDelivr caches
        /// branch refs and is tried last.
        /// </summary>
        internal static IEnumerable<string> GithubMirrors(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                yield break;

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                !uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                yield return url;
                yield break;
            }

            string[] parts = uri.AbsolutePath.TrimStart('/').Split('/', 4);
            if (parts.Length < 4)
            {
                yield return url;
                yield break;
            }

            string owner = parts[0];
            string repo = parts[1];
            string branch = parts[2];
            string path = parts[3];
            yield return $"https://ghfast.top/{url}";
            yield return url;
            yield return $"https://cdn.jsdelivr.net/gh/{owner}/{repo}@{branch}/{path}";
        }

        /// <summary>Download and parse a published <c>catalog.json</c>.</summary>
        private static List<ModMarketEntry>? TryDownload(string url, out string error, out DateTime? syncedAt, out bool valid)
        {
            error = "";
            syncedAt = null;
            valid = false;
            if (!HttpDownloader.TryGetString(url, TimeSpan.FromSeconds(45), 128L * 1024 * 1024, out string body, out error))
                return null;

            try
            {
                List<ModMarketEntry> entries = ParseCatalogJson(body, "CurseForge", out syncedAt);
                valid = true;
                return entries;
            }
            catch (Exception ex)
            {
                error = $"{ex.Message}（{url}）";
                return null;
            }
        }

        /// <summary>Sync directly from the CurseForge API (needs a key).</summary>
        private static List<ModMarketEntry>? FetchOfficial(out string error, out DateTime? syncedAt)
        {
            error = "";
            syncedAt = null;
            var collected = new List<ModMarketEntry>(TargetCount);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int pages = (int)Math.Ceiling(TargetCount / (double)PageSize);
            for (int page = 0; page < pages; page++)
            {
                if (collected.Count >= TargetCount)
                    break;

                IReadOnlyList<ModMarketEntry> found = SmapiModMarketApi.FetchCurseForgePage(page * PageSize, PageSize, out string? pageError);
                if (pageError != null)
                {
                    error = pageError;
                    break;
                }

                if (found.Count == 0)
                    break;

                foreach (ModMarketEntry entry in found)
                {
                    if (entry.ModId.Length == 0 || !seen.Add(entry.ModId))
                        continue;
                    collected.Add(entry);
                    if (collected.Count >= TargetCount)
                        break;
                }

                lock (Sync) _stagePercent = (int)Math.Round((page + 1) * 100.0 / pages);
            }

            if (collected.Count > 0)
            {
                syncedAt = DateTime.UtcNow;
                return collected;
            }

            if (error.Length == 0)
                error = SmapiModMarket.CurseForgeApiKey.Length == 0
                    ? "未配置 CurseForge API Key。"
                    : "官方 API 没有返回任何 mod。";
            return null;
        }

        private static string DescribeSource(string source) => source switch
        {
            "gitee" => "Gitee",
            "official" => "CurseForge 官方 API",
            _ => "GitHub"
        };

        /// <summary>Filtered, sorted, paginated view of the cached catalogue.</summary>
        internal static IReadOnlyList<ModMarketEntry> Search(
            string query,
            int page,
            int pageSize,
            string sort,
            string only,
            HashSet<string>? installedKeys,
            out int total,
            out string? error)
        {
            EnsureLoaded();
            error = null;
            total = 0;

            List<ModMarketEntry> snapshot;
            bool syncing;
            DateTime? syncedAt;
            string lastError;
            bool pendingFirst;
            lock (Sync)
            {
                snapshot = Entries.ToList();
                syncing = _syncing;
                syncedAt = _syncedAtUtc;
                lastError = _error;
                pendingFirst = _pendingFirstSync;
            }

            if (snapshot.Count == 0)
            {
                if (syncing)
                    error = "正在同步 Forge 目录，请稍后刷新。";
                else if (pendingFirst)
                    error = "Forge 目录还没有生成：等待 GitHub Actions 首次同步（每 6 小时）。也可以先用「按 ID 安装」。";
                else if (lastError.Length > 0)
                    error = $"Forge 目录同步失败：{lastError}";
                else if (SmapiModMarket.CurseForgeApiKey.Length == 0 &&
                         !string.IsNullOrWhiteSpace(SmapiModMarket.Config.CatalogGithubUrl) &&
                         (SmapiModMarket.Config.CatalogSource ?? "github") == "official")
                    error = "线路「官方 API」需要 CurseForge API Key；请改选 GitHub / Gitee 线路。";
                else
                    error = "Forge 目录还是空的，后台正在同步；也可以点「同步目录」立即拉取。";
                return Array.Empty<ModMarketEntry>();
            }

            IEnumerable<ModMarketEntry> filtered = snapshot;
            if (query.Length > 0)
            {
                filtered = filtered.Where(entry =>
                    entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    entry.Author.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    entry.Summary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    entry.ModId == query);
            }

            if (only != "all" && installedKeys != null)
            {
                filtered = filtered.Where(entry =>
                {
                    bool installed = installedKeys.Contains($"{entry.Source}|{entry.ModId}");
                    return only == "installed" ? installed : !installed;
                });
            }

            filtered = sort switch
            {
                "name" => filtered.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase),
                "updated" => filtered.OrderByDescending(entry => entry.UpdatedAt).ThenByDescending(entry => entry.Downloads),
                _ => filtered.OrderByDescending(entry => entry.Downloads).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            };

            ModMarketEntry[] matches = filtered.ToArray();
            total = matches.Length;
            ModMarketEntry[] result = matches.Skip(Math.Max(0, page - 1) * pageSize).Take(pageSize).ToArray();
            if (result.Length == 0)
            {
                error = only == "all"
                    ? $"目录里没有与“{query}”匹配的 mod；同名 mod 可用「按 ID 安装」。"
                    : "当前筛选条件下没有 mod，试试切换筛选或换一页。";
            }

            _ = syncedAt;
            return result;
        }

        /// <summary>Short human summary for the dashboard.</summary>
        internal static string Describe()
        {
            EnsureLoaded();
            int count;
            DateTime? syncedAt;
            bool syncing;
            string lastError;
            bool pendingFirst;
            lock (Sync)
            {
                count = Entries.Count;
                syncedAt = _syncedAtUtc;
                syncing = _syncing;
                lastError = _error;
                pendingFirst = _pendingFirstSync;
            }

            if (syncing)
                return $"正在同步 Forge 目录（{StagePercent}%）…";
            if (count == 0)
                return pendingFirst
                    ? "目录待生成（等待 GitHub Actions 首次同步）"
                    : lastError.Length > 0 ? $"目录同步失败：{lastError}" : "目录未同步（后台会自动重试）";
            string when = syncedAt?.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "-";
            return $"目录 {count} 条 · 来源 {DescribeSource(Source)} · 上次同步 {when}";
        }

        // ------------------------------------------------------------------ cache file

        private static void EnsureLoaded()
        {
            lock (Sync)
            {
                if (_loaded)
                    return;
            }

            var entries = new List<ModMarketEntry>();
            DateTime? syncedAt = null;
            try
            {
                string path = CachePath;
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path).TrimStart('\uFEFF');
                    entries = ParseCatalogJson(json, "CurseForge", out syncedAt);
                }
            }
            catch (Exception ex)
            {
                Log.Warn(Category, $"读取 Forge 目录缓存失败：{ex.Message}");
            }

            lock (Sync)
            {
                Entries.Clear();
                Entries.AddRange(entries);
                _syncedAtUtc = syncedAt ?? (entries.Count > 0 ? File.GetLastWriteTimeUtc(CachePath) : null);
                _loaded = true;
            }
        }

        /// <summary>Parses a <c>catalog.json</c> / <c>forge-cache.json</c> document.</summary>
        internal static List<ModMarketEntry> ParseCatalogJson(string json, string sourceName, out DateTime? syncedAt)
        {
            syncedAt = null;
            var entries = new List<ModMarketEntry>();
            JsonNode? root = JsonNode.Parse(json);
            if (root?["mods"] is not JsonArray array)
                return entries;

            foreach (JsonNode? item in array)
            {
                var entry = new ModMarketEntry
                {
                    Source = sourceName,
                    ModId = SmapiModMarketApi.Text(item?["modId"]) ?? "",
                    Name = SmapiModMarketApi.Text(item?["name"]) ?? "",
                    Author = SmapiModMarketApi.Text(item?["author"]) ?? "",
                    Summary = SmapiModMarketApi.Text(item?["summary"]) ?? "",
                    Version = SmapiModMarketApi.Text(item?["version"]) ?? "",
                    PageUrl = SmapiModMarketApi.Text(item?["pageUrl"]) ?? "",
                    ImageUrl = SmapiModMarketApi.Text(item?["imageUrl"]) ?? "",
                    FileId = SmapiModMarketApi.Text(item?["fileId"]) ?? "",
                    Downloads = SmapiModMarketApi.ParseNumber(item?["downloads"]),
                    UpdatedAt = SmapiModMarketApi.ParseNumber(item?["updatedAt"])
                };
                if (entry.ModId.Length > 0)
                    entries.Add(entry);
            }

            if (SmapiModMarketApi.Text(root?["syncedAtUtc"]) is string stamp &&
                DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
            {
                syncedAt = parsed.ToUniversalTime();
            }

            return entries;
        }

        private static void Save()
        {
            lock (Sync)
            {
                try
                {
                    var mods = new JsonArray();
                    foreach (ModMarketEntry entry in Entries)
                    {
                        mods.Add(new JsonObject
                        {
                            ["modId"] = entry.ModId,
                            ["name"] = entry.Name,
                            ["author"] = entry.Author,
                            ["summary"] = entry.Summary,
                            ["version"] = entry.Version,
                            ["pageUrl"] = entry.PageUrl,
                            ["imageUrl"] = entry.ImageUrl,
                            ["fileId"] = entry.FileId,
                            ["downloads"] = entry.Downloads,
                            ["updatedAt"] = entry.UpdatedAt
                        });
                    }

                    var document = new JsonObject
                    {
                        ["syncedAtUtc"] = (_syncedAtUtc ?? DateTime.UtcNow).ToString("o", CultureInfo.InvariantCulture),
                        ["source"] = "CurseForge/api",
                        ["mods"] = mods
                    };

                    string path = CachePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    string temp = path + ".tmp";
                    File.WriteAllText(temp, document.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
                    File.Move(temp, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    Log.Warn(Category, $"写入 Forge 目录缓存失败：{ex.Message}");
                }
            }
        }
    }
}
