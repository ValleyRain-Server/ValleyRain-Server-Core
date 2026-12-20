#pragma warning disable SYSLIB0050

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace ValleyRain
{
    /// <summary>
    /// Notify-only update check against GitHub or Gitee releases. It never downloads or replaces
    /// files; it only reports that a newer version exists.
    /// </summary>
    internal static class UpdateChecker
    {
        public sealed class UpdateResult
        {
            public bool Checked { get; init; }
            public bool UpdateAvailable { get; init; }
            public string CurrentVersion { get; init; } = "";
            public string LatestVersion { get; init; } = "";
            public string Source { get; init; } = "";
            public string? Url { get; init; }
            public string? Error { get; init; }
            public string? AssetName { get; init; }
            public string? AssetUrl { get; init; }
            public long AssetSize { get; init; }
            public IReadOnlyList<(string Name, string Url, long Size, string Digest, string ChecksumUrl)> Assets { get; init; } =
                Array.Empty<(string, string, long, string, string)>();
        }

        private sealed class ReleaseAsset
        {
            public string Name { get; init; } = "";
            public string Url { get; init; } = "";
            public long Size { get; init; }
            public string Digest { get; init; } = "";

            /// <summary>Matching <c>.sha256</c> asset URL when the release API provided no digest.</summary>
            public string ChecksumUrl { get; init; } = "";
        }

        private sealed class ReleaseInfo
        {
            public string Tag { get; init; } = "";
            public string? Url { get; init; }
            public ReleaseAsset? Asset { get; init; }
            public IReadOnlyList<ReleaseAsset> Assets { get; init; } = Array.Empty<ReleaseAsset>();
        }

        private static readonly HttpClient Http = CreateClient();
        private static readonly HttpClient ChecksumClient = CreateChecksumClient();
        private static int _checking;
        private static UpdateResult? _lastResult;

        /// <summary>Result of the most recent completed check, or null before the first one.</summary>
        public static UpdateResult? LastResult => Volatile.Read(ref _lastResult);

        public static bool IsChecking => Volatile.Read(ref _checking) == 1;

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ValleyRain-UpdateChecker/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return client;
        }

        private static HttpClient CreateChecksumClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ValleyRain-UpdateChecker/1.0");
            return client;
        }

        /// <summary>Runs the startup check on a background thread (no-op when disabled).</summary>
        public static void CheckOnStartupAsync()
        {
            ServerConfig.UpdateSection config = ServerConfig.Current.Update;
            if (!config.Enabled || !config.CheckOnStartup || string.IsNullOrWhiteSpace(config.Repository))
                return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                UpdateResult result = Check();
                if (result.UpdateAvailable)
                {
                    Log.Info("Update",
                        $"发现新版本 {result.LatestVersion}（当前 {result.CurrentVersion}，来源 {result.Source}）：{result.Url}");
                    Log.Info("Update", "仅为提示：不会自动下载或替换文件。");
                }
                else if (result.Error != null)
                {
                    Log.Debug("Update", $"更新检查失败：{result.Error}");
                }
                else if (result.Checked)
                {
                    Log.Info("Update", $"已是最新版本 {result.CurrentVersion}。");
                }
            });
        }

        public static UpdateResult Check()
        {
            if (Interlocked.Exchange(ref _checking, 1) == 1)
                return new UpdateResult { Checked = false, Error = "已有一个更新检查正在进行。" };

            UpdateResult result;
            try
            {
                result = CheckCore();
            }
            finally
            {
                Interlocked.Exchange(ref _checking, 0);
            }

            Volatile.Write(ref _lastResult, result);
            return result;
        }

        /// <summary>Queues a check on the thread pool; use <see cref="LastResult"/> to observe it.</summary>
        public static void CheckInBackground()
        {
            ThreadPool.QueueUserWorkItem(_ => Check());
        }

        private static UpdateResult CheckCore()
        {
            ServerConfig.UpdateSection config = ServerConfig.Current.Update;
            string repository = (config.Repository ?? "").Trim().Trim('/');
            string current = Banner.Version;

            if (repository.Length == 0)
                return new UpdateResult { Checked = false, CurrentVersion = current, Error = "未配置 Update.Repository（owner/repo）。" };

            string[] sources = config.Source switch
            {
                "github" => new[] { "github" },
                "gitee" => new[] { "gitee" },
                _ => new[] { "github", "gitee" }
            };

            string? lastError = null;
            foreach (string source in sources)
            {
                try
                {
                    ReleaseInfo? release = FetchLatest(source, repository);
                    if (release == null)
                    {
                        lastError = $"{source} 未返回发布版本。";
                        continue;
                    }

                    bool newer = IsNewer(current, release.Tag);
                    return new UpdateResult
                    {
                        Checked = true,
                        UpdateAvailable = newer,
                        CurrentVersion = current,
                        LatestVersion = release.Tag,
                        Source = source,
                        Url = release.Url,
                        AssetName = release.Asset?.Name,
                        AssetUrl = release.Asset?.Url,
                        AssetSize = release.Asset?.Size ?? 0,
                        Assets = release.Assets
                            .Select(asset => (asset.Name, asset.Url, asset.Size, asset.Digest, asset.ChecksumUrl))
                            .ToList()
                    };
                }
                catch (Exception ex)
                {
                    lastError = $"{source}: {ex.Message}";
                }
            }

            return new UpdateResult { Checked = false, CurrentVersion = current, Error = lastError ?? "无法获取版本信息。" };
        }

        private static ReleaseInfo? FetchLatest(string source, string repository)
        {
            string endpoint = source == "gitee"
                ? $"https://gitee.com/api/v5/repos/{repository}/releases/latest"
                : $"https://api.github.com/repos/{repository}/releases/latest";

            using HttpResponseMessage response = Http.GetAsync(endpoint).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                return null;

            string json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            string? tag = root.TryGetProperty("tag_name", out JsonElement tagElement) ? tagElement.GetString() : null;
            string? url = root.TryGetProperty("html_url", out JsonElement urlElement) ? urlElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag))
                return null;

            List<ReleaseAsset> assets = CollectAssets(root);
            return new ReleaseInfo
            {
                Tag = tag!.Trim(),
                Url = url,
                Asset = PickAsset(assets),
                Assets = assets
            };
        }

        private static List<ReleaseAsset> CollectAssets(JsonElement root)
        {
            var candidates = new List<ReleaseAsset>();
            if (!root.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
                return candidates;

            var checksumUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var all = new List<(string Name, string Url, long Size, string Digest)>();
            foreach (JsonElement item in assets.EnumerateArray())
            {
                string name = item.TryGetProperty("name", out JsonElement nameElement)
                    ? nameElement.GetString() ?? ""
                    : "";
                string url = item.TryGetProperty("browser_download_url", out JsonElement urlElement)
                    ? urlElement.GetString() ?? ""
                    : "";
                long size = item.TryGetProperty("size", out JsonElement sizeElement) &&
                            sizeElement.ValueKind == JsonValueKind.Number &&
                            sizeElement.TryGetInt64(out long parsed)
                    ? parsed
                    : 0;
                string digest = item.TryGetProperty("digest", out JsonElement digestElement)
                    ? digestElement.GetString() ?? ""
                    : "";

                if (name.Length == 0 || url.Length == 0)
                    continue;

                all.Add((name, url, size, digest));
                if (name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    string baseName = name[..^".sha256".Length].Trim();
                    if (baseName.Length > 0)
                        checksumUrls[baseName] = url;
                }
            }

            foreach (var item in all)
            {
                string name = item.Name;
                if (name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool archive = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                               name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                               name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
                if (!archive)
                    continue;

                string checksumUrl = "";
                if (item.Digest.Length == 0)
                    checksumUrls.TryGetValue(name, out checksumUrl!);
                candidates.Add(new ReleaseAsset
                {
                    Name = name,
                    Url = item.Url,
                    Size = item.Size,
                    Digest = item.Digest,
                    ChecksumUrl = checksumUrl ?? ""
                });
            }
            return candidates;
        }

        private static ReleaseAsset? PickAsset(IReadOnlyList<ReleaseAsset> candidates)
        {
            // Windows-only product: prefer the asset that matches the current CPU architecture
            // (win-x64 / win-arm64) before falling back to any Windows package.
            string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            string[] tokens = { $"win-{arch}", $"windows-{arch}", $"win_{arch}", arch, "win", "windows" };
            foreach (string token in tokens)
            {
                ReleaseAsset? match = candidates.FirstOrDefault(asset =>
                    asset.Name.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    return match;
            }

            return candidates.FirstOrDefault();
        }

        /// <summary>Downloads the latest release asset into <c>updates/</c> (never replaces the running server).</summary>
        public static bool DownloadLatestAsset(string? preferredName, out string message)
        {
            message = "";
            UpdateResult? result = LastResult;
            if (result?.AssetUrl == null || result.AssetName == null)
            {
                message = "没有可下载的更新资产，请先检查更新并确认仓库包含构建产物。";
                return false;
            }

            string url = result.AssetUrl;
            string name = result.AssetName;
            string digest = "";
            string checksumUrl = "";
            if (!string.IsNullOrWhiteSpace(preferredName))
            {
                var match = result.Assets.FirstOrDefault(asset =>
                    asset.Name.Equals(preferredName, StringComparison.OrdinalIgnoreCase) ||
                    asset.Name.Contains(preferredName, StringComparison.OrdinalIgnoreCase));
                if (match.Name != null)
                {
                    url = match.Url;
                    name = match.Name;
                    digest = match.Digest;
                    checksumUrl = match.ChecksumUrl;
                }
                else if (result.Assets.Count > 0)
                {
                    message = $"发布中没有找到指定更新资产 '{preferredName}'。";
                    return false;
                }
            }
            else if (result.Assets.Count > 0 && !string.IsNullOrWhiteSpace(result.AssetName))
            {
                var match = result.Assets.FirstOrDefault(asset =>
                    asset.Name.Equals(result.AssetName, StringComparison.OrdinalIgnoreCase));
                if (match.Name != null)
                {
                    digest = match.Digest;
                    checksumUrl = match.ChecksumUrl;
                }
            }

            if (!IsTrustedAssetUrl(url, out Uri? uri))
            {
                message = $"更新资产下载地址不可信：{url}";
                return false;
            }

            name = Path.GetFileName(name);
            if (name.Length == 0)
                name = $"ValleyRain-{result.LatestVersion}.zip";

            string directory = Path.Combine(AppContext.BaseDirectory, "updates");
            string target = Path.Combine(directory, name);
            string temp = target + ".part-" + Guid.NewGuid().ToString("N")[..8];

            try
            {
                Directory.CreateDirectory(directory);
                long total = HttpDownloader.DownloadToFile(
                    new[] { url },
                    temp,
                    new DownloadOptions { MaxBytes = 512L * 1024 * 1024, Parallelism = 4 },
                    out _);

                // Release APIs do not always expose a digest; fall back to a matching .sha256
                // asset so the downloaded package is still verified before it is kept.
                if (string.IsNullOrWhiteSpace(digest) && !string.IsNullOrWhiteSpace(checksumUrl))
                {
                    if (!TryFetchChecksum(checksumUrl, out string checksumDigest, out string checksumError))
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        message = checksumError;
                        Log.Warn("Update", message);
                        return false;
                    }
                    digest = checksumDigest;
                }

                if (!string.IsNullOrWhiteSpace(digest))
                {
                    const string prefix = "sha256:";
                    if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        message = $"不支持的更新资产摘要格式：{digest}";
                        return false;
                    }
                    string expected = digest[prefix.Length..].Trim();
                    string actual;
                    using (FileStream stream = File.OpenRead(temp))
                        actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        message = $"更新包 SHA-256 校验失败：期望 {expected}，实际 {actual}。";
                        Log.Warn("Update", message);
                        return false;
                    }
                }

                File.Move(temp, target, overwrite: true);
                message = $"已下载到 {target}（{total / 1024.0 / 1024.0:F1} MB）。请手动替换并重启服务端。";
                Log.Info("Update", message);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                message = $"下载更新包失败：{ex.Message}";
                return false;
            }
        }

        private static bool IsTrustedAssetUrl(string url, out Uri? uri)
        {
            uri = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) ||
                !parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string host = parsed.Host;
            bool trusted = host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
                           host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                           host.Equals("gitee.com", StringComparison.OrdinalIgnoreCase) ||
                           host.EndsWith(".gitee.com", StringComparison.OrdinalIgnoreCase);
            if (!trusted)
                return false;
            uri = parsed;
            return true;
        }

        private static bool TryFetchChecksum(string checksumUrl, out string digest, out string error)
        {
            digest = "";
            error = "";
            if (!IsTrustedAssetUrl(checksumUrl, out Uri? uri))
            {
                error = $"更新包校验文件地址不可信：{checksumUrl}";
                return false;
            }

            try
            {
                using HttpResponseMessage response = ChecksumClient
                    .GetAsync(uri!, HttpCompletionOption.ResponseHeadersRead)
                    .GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                {
                    error = $"获取更新包校验文件失败：HTTP {(int)response.StatusCode}。";
                    return false;
                }
                if (response.Content.Headers.ContentLength is > 4096)
                {
                    error = "更新包校验文件过大，已拒绝。";
                    return false;
                }

                using Stream stream = response.Content.ReadAsStream();
                using var reader = new StreamReader(stream);
                char[] buffer = new char[4097];
                int read = reader.ReadBlock(buffer, 0, buffer.Length);
                if (read > 4096)
                {
                    error = "更新包校验文件过大，已拒绝。";
                    return false;
                }
                string text = new string(buffer, 0, read);
                if (!TryParseSha256(text, out string hash))
                {
                    error = "更新包校验文件格式无效（未找到 SHA-256 摘要）。";
                    return false;
                }
                digest = "sha256:" + hash;
                return true;
            }
            catch (Exception ex)
            {
                error = $"获取更新包校验文件失败：{ex.Message}";
                return false;
            }
        }

        private static bool TryParseSha256(string text, out string hash)
        {
            hash = "";
            foreach (string token in text.Split(new[] { ' ', '\t', '\r', '\n', '=', '*' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = token.Trim();
                if (candidate.Length == 64 && candidate.All(Uri.IsHexDigit))
                {
                    hash = candidate.ToLowerInvariant();
                    return true;
                }
            }
            return false;
        }

        /// <summary>SemVer-ish comparison; returns true when <paramref name="latest"/> is newer than <paramref name="current"/>.</summary>
        public static bool IsNewer(string current, string latest)
        {
            if (!TryParse(current, out int[] currentParts, out bool currentPre) ||
                !TryParse(latest, out int[] latestParts, out bool latestPre))
            {
                // Unparseable versions: only treat a clearly different tag as an update signal.
                return !string.Equals(current, latest, StringComparison.OrdinalIgnoreCase);
            }

            int length = Math.Max(currentParts.Length, latestParts.Length);
            for (int i = 0; i < length; i++)
            {
                int a = i < currentParts.Length ? currentParts[i] : 0;
                int b = i < latestParts.Length ? latestParts[i] : 0;
                if (b != a)
                    return b > a;
            }

            // Same core version: a release outranks its prerelease.
            if (currentPre && !latestPre)
                return true;
            return false;
        }

        private static bool TryParse(string text, out int[] parts, out bool prerelease)
        {
            parts = Array.Empty<int>();
            prerelease = false;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string value = text.Trim().TrimStart('v', 'V');
            int dash = value.IndexOf('-');
            prerelease = dash >= 0;
            string core = dash >= 0 ? value[..dash] : value;
            if (core.Length == 0)
                return false;

            string[] segments = core.Split('.');
            var parsed = new int[segments.Length];
            for (int i = 0; i < segments.Length; i++)
            {
                if (!int.TryParse(segments[i], out parsed[i]))
                    return false;
            }

            parts = parsed;
            return true;
        }
    }
}
