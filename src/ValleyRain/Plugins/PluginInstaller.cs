#pragma warning disable SYSLIB0050

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace ValleyRain
{
    /// <summary>
    /// Downloads and validates <c>.vsp</c> packages for <c>plugins install &lt;url&gt;</c>,
    /// <c>plugins update</c> and <c>plugins check-updates</c>. Downloads run off the
    /// simulation thread; the caller applies them on the main thread.
    /// </summary>
    internal static class PluginInstaller
    {
        private const long MaxPackageBytes = 50L * 1024 * 1024;

        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ValleyRain/" + Banner.Version);
            return client;
        }

        public static bool IsUrl(string value)
        {
            string text = (value ?? "").Trim();
            return text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Downloads a package to a temp file and validates it. Returns null on success.</summary>
        public static string? Download(string url, out string? tempPath, string? expectedSha256 = null)
        {
            tempPath = null;
            if (!IsUrl(url))
                return "只支持 http/https 链接。";

            string target = Path.Combine(Path.GetTempPath(), "vrs-plugin-" + Guid.NewGuid().ToString("N") + ".vsp");
            try
            {
                HttpDownloader.DownloadToFile(
                    new[] { url },
                    target,
                    new DownloadOptions
                    {
                        MaxBytes = MaxPackageBytes,
                        Parallelism = 4,
                        Timeout = TimeSpan.FromSeconds(30)
                    },
                    out _);

                string? error = Validate(target);
                if (error != null)
                {
                    TryDelete(target);
                    return error;
                }

                if (!string.IsNullOrWhiteSpace(expectedSha256))
                {
                    string expected = expectedSha256.Trim();
                    if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        expected = expected[7..].Trim();

                    string actual;
                    using (var stream = File.OpenRead(target))
                        actual = Convert.ToHexString(SHA256.HashData(stream));
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(target);
                        return $"插件包 SHA-256 校验失败（期望 {expected}，实际 {actual}）。";
                    }
                }

                tempPath = target;
                return null;
            }
            catch (Exception ex) when (ex is TaskCanceledException || ex.Message.Contains("超时", StringComparison.Ordinal))
            {
                TryDelete(target);
                return "下载超时（30 秒）。";
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("过大", StringComparison.Ordinal) ||
                                                      ex.Message.Contains("上限", StringComparison.Ordinal))
            {
                TryDelete(target);
                return "插件包过大（上限 50 MB）。";
            }
            catch (Exception ex)
            {
                TryDelete(target);
                return $"下载失败：{ex.Message}";
            }
        }

        /// <summary>Checks that a file is a readable .vsp with at least one DLL.</summary>
        public static string? Validate(string path)
        {
            try
            {
                using ZipArchive zip = ZipFile.OpenRead(path);
                bool hasDll = zip.Entries.Any(entry =>
                    entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && entry.Length > 0);
                if (!hasDll)
                    return "文件不是有效的插件包（没有 DLL）。";

                PluginManifest manifest = PluginPackage.ReadManifest(path, Path.GetFileNameWithoutExtension(path));
                if (string.IsNullOrWhiteSpace(manifest.Name))
                    return "插件包缺少 plugin.json 中的 name。";
                return null;
            }
            catch (InvalidDataException)
            {
                return "文件不是有效的 ZIP 容器（.vsp 应为 ZIP）。";
            }
            catch (Exception ex)
            {
                return $"读取插件包失败：{ex.Message}";
            }
        }

        /// <summary>Reads name/version/update url out of a package file.</summary>
        public static PluginManifest ReadInfo(string path) =>
            PluginPackage.ReadManifest(path, Path.GetFileNameWithoutExtension(path));

        /// <summary>Downloads a small text resource (repository index). Returns null on success.</summary>
        public static string? DownloadText(string url, out string? text)
        {
            text = null;
            if (!IsUrl(url))
                return "只支持 http/https 链接。";

            const int maxBytes = 2 * 1024 * 1024;
            try
            {
                using HttpResponseMessage response = Client
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead)
                    .GetAwaiter()
                    .GetResult();
                if (!response.IsSuccessStatusCode)
                    return $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                long? length = response.Content.Headers.ContentLength;
                if (length.HasValue && length.Value > maxBytes)
                    return $"索引文件过大（{length.Value / 1024} KB，上限 2 MB）。";

                using Stream input = response.Content.ReadAsStream();
                using var reader = new StreamReader(input);
                string body = reader.ReadToEnd();
                if (body.Length > maxBytes)
                    return "索引文件过大（上限 2 MB）。";
                text = body;
                return null;
            }
            catch (TaskCanceledException)
            {
                return "下载超时（30 秒）。";
            }
            catch (Exception ex)
            {
                return $"下载失败：{ex.Message}";
            }
        }

        public static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Temp files are best-effort.
            }
        }
    }
}
