#pragma warning disable SYSLIB0050

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;

namespace ValleyRain
{
    /// <summary>
    /// Serves every instance WebUI under <c>/i/&lt;id&gt;/</c> on the panel port.
    /// Static files come straight from the shared <c>webui/</c> folder; <c>/i/&lt;id&gt;/api/*</c>
    /// is reverse-proxied to the running instance, or handled by <see cref="PanelOfflineApi"/>
    /// directly against the instance folder while the instance is stopped.
    /// </summary>
    internal static class PanelWebUi
    {
        private static readonly HttpClient ProxyClient = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxConnectionsPerServer = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true
        })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        public static void Handle(HttpListenerContext context, string trimmedPath)
        {
            Uri? uri = context.Request.Url;
            string rawPath = uri?.AbsolutePath ?? trimmedPath;
            string[] segments = rawPath.Split('/');
            if (segments.Length < 3 || !string.Equals(segments[1], "i", StringComparison.OrdinalIgnoreCase))
            {
                PanelHost.WriteText(context.Response, 404, "not found");
                return;
            }

            string id = Uri.UnescapeDataString(segments[2]);
            if (!InstanceStore.IsValidId(id) || !Directory.Exists(InstanceStore.GetInstanceRoot(id)))
            {
                PanelHost.WriteJson(context.Response, 404, new { ok = false, error = $"实例 '{id}' 不存在。" });
                return;
            }

            // /i/<id> without a trailing slash would make relative asset URLs resolve against /i/.
            if (segments.Length == 3 && !rawPath.EndsWith("/", StringComparison.Ordinal))
            {
                string location = $"/i/{Uri.EscapeDataString(id)}/{uri?.Query ?? ""}";
                context.Response.StatusCode = 302;
                context.Response.Headers["Location"] = location;
                context.Response.ContentLength64 = 0;
                context.Response.Close();
                return;
            }

            string rest = segments.Length > 3 ? "/" + string.Join("/", segments, 3, segments.Length - 3) : "/";
            string query = uri?.Query ?? "";

            if (rest.Equals("/api", StringComparison.OrdinalIgnoreCase) ||
                rest.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                if (!PanelHost.AuthorizeRequest(context.Request))
                {
                    PanelHost.WriteJson(context.Response, 401, new { ok = false, error = "unauthorized", authRequired = true });
                    return;
                }

                if (PanelHost.TryGetAlivePid(id, out _))
                    ProxyApi(context, id, rest, query);
                else
                    PanelOfflineApi.Handle(context, id, rest.ToLowerInvariant(), query);
                return;
            }

            ServeStatic(context, rest);
        }

        private static void ServeStatic(HttpListenerContext context, string rest)
        {
            if (!string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(context.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                PanelHost.WriteJson(context.Response, 405, new { ok = false, error = "method not allowed" });
                return;
            }

            string root = PanelHost.ResolveWebRoot();
            string requested = rest == "/" ? "/index.html" : rest;
            string relative = Uri.UnescapeDataString(requested).TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            string rootFull = Path.GetFullPath(root);
            string full = Path.GetFullPath(Path.Combine(rootFull, relative));

            if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                PanelHost.WriteJson(context.Response, 403, new { ok = false, error = "forbidden" });
                return;
            }
            if (Directory.Exists(full))
                full = Path.Combine(full, "index.html");
            if (!File.Exists(full))
            {
                PanelHost.WriteText(context.Response, 404, "not found");
                return;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(full);
                context.Response.StatusCode = 200;
                context.Response.ContentType = PanelHost.ContentTypeFor(full);
                context.Response.ContentLength64 = bytes.Length;
                context.Response.Headers["Cache-Control"] = "no-cache";
                context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                context.Response.Close();
            }
            catch (Exception ex)
            {
                PanelHost.WriteText(context.Response, 500, ex.Message);
            }
        }

        private const long MaxProxyRequestBodyBytes = 512L * 1024 * 1024;

        private static void ProxyApi(HttpListenerContext context, string id, string rest, string query)
        {
            InstanceRuntimeConfig config = InstanceStore.LoadRuntimeConfig(id);
            if (!config.RemoteEnabled)
            {
                PanelHost.WriteJson(context.Response, 502, new
                {
                    ok = false,
                    error = "该实例未启用 WebUI（Remote.Enabled=false），请先修改配置并重启实例。"
                });
                return;
            }

            if (config.RemotePort is < 1 or > 65535)
            {
                PanelHost.WriteJson(context.Response, 502, new { ok = false, error = "实例 WebUI 端口配置无效。" });
                return;
            }

            string? host = ResolveLocalProxyHost(config.RemoteBindAddress, out string hostError);
            if (host == null)
            {
                PanelHost.WriteJson(context.Response, 502, new { ok = false, error = hostError });
                return;
            }

            string urlHost = host.Contains(':') ? $"[{host}]" : host;
            string safeQuery = StripTokenQuery(query);
            string target = $"http://{urlHost}:{config.RemotePort}{rest}{safeQuery}";
            HttpListenerRequest incoming = context.Request;
            if (incoming.ContentLength64 > MaxProxyRequestBodyBytes)
            {
                PanelHost.WriteJson(context.Response, 413, new { ok = false, error = "request body too large" });
                return;
            }

            bool responseStarted = false;
            try
            {
                using var request = new HttpRequestMessage(new HttpMethod(incoming.HttpMethod), target);
                if (!string.IsNullOrWhiteSpace(config.RemoteToken))
                    request.Headers.TryAddWithoutValidation("X-Auth-Token", config.RemoteToken);

                string method = incoming.HttpMethod.ToUpperInvariant();
                if (method is "POST" or "PUT" or "PATCH" or "DELETE")
                {
                    if (incoming.HasEntityBody && (incoming.ContentLength64 > 0 || incoming.ContentLength64 == -1))
                    {
                        var stream = new StreamContent(incoming.InputStream);
                        if (incoming.ContentLength64 > 0)
                            stream.Headers.ContentLength = incoming.ContentLength64;
                        string? incomingContentType = incoming.ContentType;
                        if (!string.IsNullOrWhiteSpace(incomingContentType) &&
                            MediaTypeHeaderValue.TryParse(incomingContentType, out MediaTypeHeaderValue? parsed))
                        {
                            stream.Headers.ContentType = parsed;
                        }
                        request.Content = stream;
                    }
                    else
                    {
                        request.Content = new ByteArrayContent(Array.Empty<byte>());
                    }
                }

                using HttpResponseMessage response = ProxyClient.Send(request, HttpCompletionOption.ResponseHeadersRead);
                context.Response.StatusCode = (int)response.StatusCode;
                string contentType = response.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8";
                context.Response.ContentType = contentType;
                if (response.Content.Headers.ContentLength.HasValue)
                    context.Response.ContentLength64 = response.Content.Headers.ContentLength.Value;
                if (response.Content.Headers.ContentDisposition != null)
                {
                    context.Response.Headers["Content-Disposition"] =
                        response.Content.Headers.ContentDisposition.ToString();
                }
                context.Response.Headers["Cache-Control"] = "no-cache";
                responseStarted = true;

                using Stream body = response.Content.ReadAsStream();
                HttpDownloader.CopyStream(body, context.Response.OutputStream);
            }
            catch (Exception ex)
            {
                string message = ex is TaskCanceledException
                    ? "实例 WebUI 响应超时。"
                    : $"实例 WebUI 暂不可用（可能仍在启动）：{ex.Message}";
                Log.Warn("PanelWebUi", $"代理实例 {id} 请求失败：{ex.Message}");
                if (responseStarted)
                {
                    try { context.Response.Abort(); } catch { }
                }
                else
                {
                    try
                    {
                        PanelHost.WriteJson(context.Response, 502, new { ok = false, error = message });
                    }
                    catch
                    {
                        try { context.Response.Abort(); } catch { }
                    }
                }
            }
            finally
            {
                if (responseStarted)
                {
                    try { context.Response.Close(); } catch { }
                }
            }
        }

        private static string? ResolveLocalProxyHost(string bindAddress, out string error)
        {
            error = "";
            string bind = (bindAddress ?? "").Trim();
            if (bind.Length == 0 || bind is "0.0.0.0" or "::" or "[::]" or "*" or "+" or "localhost")
                return "127.0.0.1";

            string candidate = bind.Trim('[', ']');
            if (IPAddress.TryParse(candidate, out IPAddress? parsed))
            {
                if (IPAddress.IsLoopback(parsed))
                    return parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "::1" : "127.0.0.1";
                if (parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any))
                    return "127.0.0.1";
                if (IsLocalAddress(parsed))
                    return candidate;
                error = $"实例 Remote.BindAddress={bind} 不是本机地址，已拒绝面板代理。";
                return null;
            }

            try
            {
                IPAddress[] addresses = Dns.GetHostAddresses(bind);
                IPAddress? local = addresses.FirstOrDefault(IPAddress.IsLoopback)
                    ?? addresses.FirstOrDefault(IsLocalAddress);
                if (local != null)
                    return local.ToString();
            }
            catch
            {
            }

            error = $"实例 Remote.BindAddress={bind} 无法解析为本机地址，已拒绝面板代理。";
            return null;
        }

        private static bool IsLocalAddress(IPAddress address)
        {
            try
            {
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up)
                        continue;
                    foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.Equals(address))
                            return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static string StripTokenQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return "";
            string trimmed = query.TrimStart('?');
            string[] pairs = trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries);
            string[] kept = pairs.Where(pair =>
            {
                string key = pair.Split('=', 2)[0];
                try { key = Uri.UnescapeDataString(key); } catch { }
                return !key.Equals("token", StringComparison.OrdinalIgnoreCase);
            }).ToArray();
            return kept.Length == 0 ? "" : "?" + string.Join("&", kept);
        }
    }
}
