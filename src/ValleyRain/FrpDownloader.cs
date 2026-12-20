#pragma warning disable SYSLIB0050

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace ValleyRain
{
    /// <summary>
    /// Downloads the official Sakura FRP client (<c>frpc</c>) from Sakura's public client endpoint
    /// (<c>https://api.natfrp.com/v4/system/clients</c>), verifying the published MD5.
    ///
    /// A verified copy is bundled under <c>frp/</c> beside the server, so downloads are only needed
    /// to repair or update that copy.
    /// </summary>
    internal static class FrpDownloader
    {
        private const string ClientsUrl = "https://api.natfrp.com/v4/system/clients";

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ValleyRain-FrpDownloader/1.0");
            return client;
        }

        public static string? Download(bool force, out string message)
        {
            string? temp = null;
            try
            {
                string target = ResolveTargetPath();

                (string url, string hash, long size, string version)? client = ResolveClient();
                if (client == null)
                {
                    message = "未能从樱花 FRP 客户端接口取到当前平台的 frpc 下载地址。";
                    return null;
                }

                var info = client.Value;
                if (string.IsNullOrWhiteSpace(info.hash) ||
                    info.hash.Length != 32 ||
                    !info.hash.All(Uri.IsHexDigit))
                {
                    message = "樱花 FRP 接口未提供有效的 MD5 校验值，已拒绝下载未校验的 frpc。";
                    Log.Warn("Frp", message);
                    return null;
                }
                if (!Uri.TryCreate(info.url, UriKind.Absolute, out Uri? uri) ||
                    !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                    !IsTrustedHost(uri.Host))
                {
                    message = $"樱花 FRP 客户端下载地址不可信：{info.url}";
                    Log.Warn("Frp", message);
                    return null;
                }

                if (File.Exists(target) && !force)
                {
                    string existingHash;
                    using (FileStream stream = File.OpenRead(target))
                        existingHash = Convert.ToHexString(MD5.HashData(stream)).ToLowerInvariant();
                    if (string.Equals(existingHash, info.hash, StringComparison.OrdinalIgnoreCase))
                    {
                        message = $"frpc 已存在且校验通过：{target}（使用 frp download --force 重新下载）。";
                        return target;
                    }
                    Log.Warn("Frp", $"已有 frpc 校验不匹配（{existingHash} != {info.hash}），将重新下载。");
                }

                message = $"正在下载樱花 frpc {info.version}（约 {info.size / 1024 / 1024.0:F1} MB）…";
                Log.Info("Frp", message);

                string? directory = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
                long total = HttpDownloader.DownloadToFile(
                    new[] { info.url },
                    temp,
                    new DownloadOptions { MaxBytes = 512L * 1024 * 1024, Parallelism = 4 },
                    out _);
                if (total == 0)
                {
                    message = "下载到的 frpc 是空文件。";
                    return null;
                }
                if (info.size > 0 && total != info.size)
                {
                    message = $"frpc 下载大小不符：期望 {info.size} 字节，实际 {total} 字节。";
                    Log.Warn("Frp", message);
                    return null;
                }

                string actual;
                using (FileStream stream = File.OpenRead(temp))
                    actual = Convert.ToHexString(MD5.HashData(stream)).ToLowerInvariant();
                if (!string.Equals(actual, info.hash, StringComparison.OrdinalIgnoreCase))
                {
                    message = $"frpc 校验失败：官方 MD5 为 {info.hash}，实际为 {actual}。已放弃本次下载。";
                    Log.Warn("Frp", message);
                    return null;
                }

                File.Move(temp, target, overwrite: true);
                temp = null;

                message = $"樱花 frpc {info.version} 已就绪（MD5 校验通过）：{target}";
                Log.Info("Frp", message);
                return target;
            }
            catch (Exception ex)
            {
                message = $"下载樱花 frpc 失败：{ex.Message}";
                Log.Warn("Frp", message);
                return null;
            }
            finally
            {
                if (temp != null)
                {
                    try
                    {
                        if (File.Exists(temp))
                            File.Delete(temp);
                    }
                    catch
                    {
                        // Temp files are best-effort.
                    }
                }
            }
        }

        private static bool IsTrustedHost(string host)
        {
            return host.Equals("natfrp.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".natfrp.com", StringComparison.OrdinalIgnoreCase) ||
                   host.Equals("natfrp.com.cn", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".natfrp.com.cn", StringComparison.OrdinalIgnoreCase) ||
                   host.Equals("sakurafrp.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".sakurafrp.com", StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveTargetPath()
        {
            ServerConfig.FrpSection config = ServerConfig.Current.Frp;
            string path = !string.IsNullOrWhiteSpace(config.ExecutablePath)
                ? config.ExecutablePath
                : Path.Combine("frp", "frpc.exe");

            return InstanceContext.ResolveShared(path);
        }

        private static (string url, string hash, long size, string version)? ResolveClient()
        {
            string json = Http.GetStringAsync(ClientsUrl).GetAwaiter().GetResult();
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("frpc", out JsonElement frpc) ||
                !frpc.TryGetProperty("archs", out JsonElement archs))
            {
                return null;
            }

            string arch = ResolveArchKey();
            if (!archs.TryGetProperty(arch, out JsonElement entry))
            {
                // Fall back to the first usable string URL entry.
                foreach (JsonProperty property in archs.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Object &&
                        ReadString(property.Value, "url").Length > 0)
                    {
                        entry = property.Value;
                        break;
                    }
                }

                if (entry.ValueKind != JsonValueKind.Object)
                    return null;
            }

            string url = ReadString(entry, "url");
            if (url.Length == 0)
                return null;

            string version = frpc.TryGetProperty("ver", out JsonElement ver) && ver.ValueKind == JsonValueKind.String
                ? ver.GetString() ?? ""
                : "";

            return (url, ReadString(entry, "hash"), ReadLong(entry, "size"), version);
        }

        private static string ResolveArchKey()
        {
            Architecture arch = RuntimeInformation.ProcessArchitecture;
            return arch == Architecture.Arm64 ? "windows_arm64" : "windows_amd64";
        }

        private static string ReadString(JsonElement element, string name)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return "";
            if (!element.TryGetProperty(name, out JsonElement value))
                return "";
            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        }

        private static long ReadLong(JsonElement element, string name)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return 0;
            if (!element.TryGetProperty(name, out JsonElement value))
                return 0;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : 0;
        }
    }
}
