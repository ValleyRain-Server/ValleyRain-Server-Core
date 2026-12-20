#pragma warning disable SYSLIB0050

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace ValleyRain
{
    /// <summary>Progress snapshot reported by <see cref="HttpDownloader"/> (throttled).</summary>
    internal sealed class DownloadProgress
    {
        public long BytesReceived { get; init; }
        public long? TotalBytes { get; init; }
        public double BytesPerSecond { get; init; }
    }

    internal sealed class DownloadOptions
    {
        public long MaxBytes { get; init; } = 8L * 1024 * 1024 * 1024;
        public int Parallelism { get; init; } = 4;
        public long ParallelThresholdBytes { get; init; } = 1024 * 1024;
        public int MaxRetries { get; init; } = 3;
        public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
        public Action<DownloadProgress>? Progress { get; init; }
    }

    /// <summary>
    /// Shared HTTP download pipeline: pooled keep-alive connections, large buffers and parallel
    /// Range chunks with per-chunk resume/retry, plus mirror speed ranking and mirror fallback.
    /// All methods are synchronous and are meant for background workers / HTTP listener threads.
    /// </summary>
    internal static class HttpDownloader
    {
        private const int CopyBufferSize = 256 * 1024;
        private const long MinChunkBytes = 512 * 1024;
        private const long MaxChunkBytes = 8L * 1024 * 1024;
        private const long ProbeBytes = 64 * 1024;

        // Text / small resources: transparent gzip keeps catalogue JSON downloads small.
        private static readonly HttpClient SharedClient = CreateClient(decompress: true);

        // Binary payloads and Range requests: identity encoding so byte offsets stay exact.
        private static readonly HttpClient RangeClient = CreateClient(decompress: false);

        private static HttpClient CreateClient(bool decompress)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = decompress ? DecompressionMethods.All : DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(8),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 16,
                EnableMultipleHttp2Connections = true
            };
            var client = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ValleyRain/" + Cli.Banner.Version);
            return client;
        }

        /// <summary>Downloads to <paramref name="targetPath"/>, falling back through mirror URLs.</summary>
        internal static long DownloadToFile(
            IReadOnlyList<string> urls,
            string targetPath,
            DownloadOptions? options,
            out string usedUrl)
        {
            options ??= new DownloadOptions();
            string? directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var errors = new List<string>();
            foreach (string raw in urls)
            {
                string url = (raw ?? "").Trim();
                if (url.Length == 0)
                    continue;

                try
                {
                    long written = DownloadSingle(url, targetPath, options);
                    usedUrl = url;
                    return written;
                }
                catch (Exception ex)
                {
                    errors.Add($"{HostOf(url)}：{ex.Message}");
                    TryDelete(targetPath);
                }
            }

            usedUrl = "";
            throw new InvalidOperationException(errors.Count > 0
                ? string.Join("；", errors.Take(3))
                : "没有可用的下载地址。");
        }

        internal static long DownloadToFile(string url, string targetPath, DownloadOptions? options = null) =>
            DownloadToFile(new[] { url }, targetPath, options, out _);

        private static long DownloadSingle(string url, string targetPath, DownloadOptions options)
        {
            int attempts = Math.Max(0, options.MaxRetries);
            Exception? last = null;
            for (int attempt = 0; attempt <= attempts; attempt++)
            {
                try
                {
                    return DownloadSingleAttempt(url, targetPath, options);
                }
                catch (RangeUnsupportedException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or OperationCanceledException)
                {
                    last = ex;
                    if (attempt < attempts)
                        Thread.Sleep(300 * (attempt + 1));
                }
            }

            if (last is OperationCanceledException or TaskCanceledException)
                throw new InvalidOperationException("下载超时。", last);
            throw last!;
        }

        private static long DownloadSingleAttempt(string url, string targetPath, DownloadOptions options)
        {
            bool rangeSupported = false;
            long total = 0;

            using (var probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            using (var probeRequest = new HttpRequestMessage(HttpMethod.Get, url))
            {
                probeRequest.Headers.Range = new RangeHeaderValue(0, 0);
                using HttpResponseMessage probe = RangeClient.Send(probeRequest, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
                if (probe.StatusCode == HttpStatusCode.PartialContent)
                {
                    ContentRangeHeaderValue? range = probe.Content.Headers.ContentRange;
                    if (range?.Length is long length && length > 0)
                    {
                        total = length;
                        rangeSupported = true;
                    }
                }
                else if (probe.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    throw new InvalidOperationException("下载地址返回了无效的范围响应（文件可能为空）。");
                }
                else if (!probe.IsSuccessStatusCode)
                {
                    string status = $"HTTP {(int)probe.StatusCode} {probe.ReasonPhrase}";
                    if ((int)probe.StatusCode >= 500 || probe.StatusCode == HttpStatusCode.TooManyRequests)
                        throw new HttpRequestException(status);
                    throw new InvalidOperationException($"下载失败：{status}");
                }

                if (total > options.MaxBytes)
                    throw new InvalidOperationException($"文件过大（{FormatSize(total)}，上限 {FormatSize(options.MaxBytes)}）。");
            }

            if (rangeSupported && total >= options.ParallelThresholdBytes && options.Parallelism > 1)
            {
                try
                {
                    return DownloadParallel(url, targetPath, total, options);
                }
                catch (RangeUnsupportedException)
                {
                    // The server ignored chunk ranges mid-flight: fall back to one stream.
                    TryDelete(targetPath);
                }
            }

            return DownloadSequential(url, targetPath, options);
        }

        private static long DownloadSequential(string url, string targetPath, DownloadOptions options)
        {
            using var cts = new CancellationTokenSource(options.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage response = SharedClient.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                string status = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new HttpRequestException(status);
                throw new InvalidOperationException($"下载失败：{status}");
            }

            long? total = response.Content.Headers.ContentLength;
            if (total.HasValue && total.Value > options.MaxBytes)
                throw new InvalidOperationException($"文件过大（{FormatSize(total.Value)}，上限 {FormatSize(options.MaxBytes)}）。");

            using Stream input = response.Content.ReadAsStream(cts.Token);
            using var output = new FileStream(
                targetPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.SequentialScan);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                var reporter = new ProgressReporter(options.Progress, total);
                long received = 0;
                while (true)
                {
                    int read = input.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).GetAwaiter().GetResult();
                    if (read <= 0)
                        break;

                    received += read;
                    if (received > options.MaxBytes)
                        throw new InvalidOperationException($"文件超过上限 {FormatSize(options.MaxBytes)}。");
                    output.Write(buffer, 0, read);
                    reporter.Report(received);
                }

                if (total.HasValue && total.Value > 0 && received != total.Value)
                    throw new IOException($"下载不完整：已收到 {received} / {total.Value} 字节。");

                reporter.Report(received, force: true);
                return received;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private sealed class FatalHttpException : Exception
        {
            public FatalHttpException(string message) : base(message) { }
        }

        private static long DownloadParallel(string url, string targetPath, long total, DownloadOptions options)
        {
            int parallelism = Math.Clamp(options.Parallelism, 1, 16);
            long chunkSize = Math.Clamp(total / (parallelism * 2L), MinChunkBytes, MaxChunkBytes);
            int chunkCount = (int)((total + chunkSize - 1) / chunkSize);

            var reporter = new ProgressReporter(options.Progress, total);
            long writtenTotal = 0;
            int nextChunk = -1;
            int aborted = 0;
            Exception? fatal = null;
            using var abortCts = new CancellationTokenSource();

            using SafeFileHandle handle = File.OpenHandle(
                targetPath, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, preallocationSize: total);

            var workers = new Task[parallelism];
            for (int worker = 0; worker < parallelism; worker++)
            {
                workers[worker] = Task.Run(() =>
                {
                    while (Volatile.Read(ref aborted) == 0 && !abortCts.IsCancellationRequested)
                    {
                        int index = Interlocked.Increment(ref nextChunk);
                        if (index >= chunkCount)
                            return;

                        long start = index * chunkSize;
                        long end = Math.Min(total - 1, start + chunkSize - 1);
                        try
                        {
                            DownloadChunk(url, handle, start, end, options, abortCts.Token, readBytes =>
                            {
                                long current = Interlocked.Add(ref writtenTotal, readBytes);
                                reporter.Report(current);
                            });
                        }
                        catch (Exception ex)
                        {
                            if (Interlocked.Exchange(ref aborted, 1) == 0)
                                Interlocked.CompareExchange(ref fatal, ex, null);
                            try { abortCts.Cancel(); } catch { }
                            return;
                        }
                    }
                });
            }

            try
            {
                Task.WaitAll(workers);
            }
            catch (AggregateException ex)
            {
                fatal ??= ex.InnerException ?? ex;
            }

            if (fatal is RangeUnsupportedException)
                throw fatal;
            if (fatal != null)
                throw new IOException($"分块下载失败：{fatal.Message}", fatal);
            if (writtenTotal != total)
                throw new IOException($"分块下载不完整：{writtenTotal} / {total} 字节。");

            reporter.Report(total, force: true);
            return total;
        }

        private static void DownloadChunk(
            string url,
            SafeFileHandle handle,
            long start,
            long end,
            DownloadOptions options,
            CancellationToken cancellationToken,
            Action<int> onBytes)
        {
            long position = start;
            int attempt = 0;
            int maxRetries = Math.Max(0, options.MaxRetries);

            while (position <= end)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(options.Timeout);
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new RangeHeaderValue(position, end);
                    using HttpResponseMessage response = RangeClient.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
                        if (range?.From is long from && from != position)
                            throw new FatalHttpException($"CDN 返回了错误的范围（{from}，期望 {position}）。");
                    }
                    else if (response.StatusCode == HttpStatusCode.OK)
                    {
                        throw new RangeUnsupportedException();
                    }
                    else if ((int)response.StatusCode >= 500 ||
                             response.StatusCode == HttpStatusCode.TooManyRequests ||
                             response.StatusCode == HttpStatusCode.RequestTimeout)
                    {
                        throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                    }
                    else
                    {
                        throw new FatalHttpException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                    }

                    using Stream input = response.Content.ReadAsStream(cts.Token);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                    try
                    {
                        while (position <= end)
                        {
                            int toRead = (int)Math.Min(buffer.Length, end - position + 1);
                            int read = input.ReadAsync(buffer.AsMemory(0, toRead), cts.Token).GetAwaiter().GetResult();
                            if (read <= 0)
                                break;

                            RandomAccess.Write(handle, buffer.AsSpan(0, read), position);
                            position += read;
                            onBytes(read);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }

                    if (position <= end)
                        throw new IOException("连接提前结束。");
                }
                catch (RangeUnsupportedException)
                {
                    throw;
                }
                catch (FatalHttpException)
                {
                    throw;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    attempt++;
                    if (attempt > maxRetries)
                        throw new IOException($"分块 {start}-{end} 下载失败：{ex.Message}", ex);
                    if (cancellationToken.WaitHandle.WaitOne(250 * attempt))
                        throw new OperationCanceledException(cancellationToken);
                }
            }
        }

        /// <summary>
        /// Downloads a text resource (catalogue JSON, index) with a whole-request timeout.
        /// The error text already includes the URL.
        /// </summary>
        internal static bool TryGetString(string url, TimeSpan timeout, long maxBytes, out string body, out string error)
        {
            body = "";
            error = "";
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using HttpResponseMessage response = SharedClient.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    error = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}（{url}）";
                    return false;
                }

                long? length = response.Content.Headers.ContentLength;
                if (length.HasValue && length.Value > maxBytes)
                {
                    error = $"响应过大（{FormatSize(length.Value)}，上限 {FormatSize(maxBytes)}）（{url}）";
                    return false;
                }

                using Stream input = response.Content.ReadAsStream(cts.Token);
                using var memory = new MemoryStream();
                byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
                try
                {
                    long total = 0;
                    while (true)
                    {
                        int read = input.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).GetAwaiter().GetResult();
                        if (read <= 0)
                            break;

                        total += read;
                        if (total > maxBytes)
                        {
                            error = $"响应过大（上限 {FormatSize(maxBytes)}）（{url}）";
                            return false;
                        }
                        memory.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                body = Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
                return true;
            }
            catch (Exception ex)
            {
                error = $"{ex.Message}（{url}）";
                return false;
            }
        }

        /// <summary>
        /// Probes mirror candidates in parallel with a small Range request and returns the
        /// reachable mirrors fastest first; unreachable ones keep their original order at the end.
        /// </summary>
        internal static IReadOnlyList<(string Name, string Url)> RankMirrors(
            IEnumerable<(string Name, string Url)> candidates,
            TimeSpan? timeout = null)
        {
            var list = candidates.Where(candidate => !string.IsNullOrWhiteSpace(candidate.Url)).ToList();
            if (list.Count <= 1)
                return list;

            TimeSpan limit = timeout ?? TimeSpan.FromSeconds(4);
            using var overall = new CancellationTokenSource(limit + TimeSpan.FromMilliseconds(500));
            var tasks = new Task<ProbeResult>[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                int index = i;
                tasks[i] = Task.Run(() => ProbeMirror(list[index].Url, index, limit, overall.Token));
            }

            // Stop as soon as a mirror answers (plus a short grace window for a faster sibling),
            // so one dead mirror can't delay a download that can already start.
            var watch = Stopwatch.StartNew();
            long successAtMs = -1;
            while (watch.Elapsed < limit)
            {
                int completed = 0;
                for (int i = 0; i < tasks.Length; i++)
                {
                    if (!tasks[i].IsCompleted)
                        continue;
                    completed++;
                    if (successAtMs < 0 && tasks[i].IsCompletedSuccessfully && tasks[i].Result.Ok)
                        successAtMs = watch.ElapsedMilliseconds;
                }

                if (completed == tasks.Length)
                    break;
                if (successAtMs >= 0 && watch.ElapsedMilliseconds - successAtMs >= 450)
                    break;
                Thread.Sleep(25);
            }

            overall.Cancel();
            try
            {
                Task.WaitAll(tasks, 400);
            }
            catch
            {
                // Individual probe failures are already captured in each task.
            }

            var ranked = new List<(ProbeResult Result, (string Name, string Url) Candidate)>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                ProbeResult result = tasks[i].IsCompletedSuccessfully
                    ? tasks[i].Result
                    : new ProbeResult { Index = i, Ok = false };
                ranked.Add((result, list[i]));
            }

            return ranked
                .OrderByDescending(item => item.Result.Ok)
                .ThenByDescending(item => item.Result.BytesPerSecond)
                .ThenBy(item => item.Result.Index)
                .Select(item => item.Candidate)
                .ToList();
        }

        private static ProbeResult ProbeMirror(string url, int index, TimeSpan timeout, CancellationToken outer)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
                cts.CancelAfter(timeout);
                var watch = Stopwatch.StartNew();
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
                using HttpResponseMessage response = RangeClient.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (response.StatusCode != HttpStatusCode.PartialContent && response.StatusCode != HttpStatusCode.OK)
                    return new ProbeResult { Index = index, Ok = false };

                using Stream input = response.Content.ReadAsStream(cts.Token);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
                try
                {
                    long received = 0;
                    while (received < ProbeBytes)
                    {
                        int read = input.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).GetAwaiter().GetResult();
                        if (read <= 0)
                            break;
                        received += read;
                    }

                    watch.Stop();
                    if (received == 0)
                        return new ProbeResult { Index = index, Ok = false };

                    double seconds = Math.Max(watch.Elapsed.TotalSeconds, 0.001);
                    return new ProbeResult { Index = index, Ok = true, BytesPerSecond = received / seconds };
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch
            {
                return new ProbeResult { Index = index, Ok = false };
            }
        }

        /// <summary>Original URL plus known official CDN mirrors for supported hosts.</summary>
        internal static IReadOnlyList<string> GetMirrorUrls(string url)
        {
            var list = new List<string>();
            string trimmed = (url ?? "").Trim();
            if (trimmed.Length == 0)
                return list;
            list.Add(trimmed);

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
                return list;

            // CurseForge serves the same file paths from several official edge hosts.
            if (uri.Host.EndsWith("forgecdn.net", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string host in new[] { "mediafilez.forgecdn.net", "edge.forgecdn.net", "media.forgecdn.net" })
                {
                    if (uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string candidate = new UriBuilder(uri) { Host = host }.Uri.AbsoluteUri;
                    if (!list.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                        list.Add(candidate);
                }
            }

            return list;
        }

        /// <summary>Copies a stream with a large pooled buffer (file downloads / proxy bodies).</summary>
        internal static void CopyStream(Stream input, Stream output)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    output.Write(buffer, 0, read);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>Copies an upload body to a file with a large pooled buffer and size cap.</summary>
        internal static long CopyToFile(Stream input, string path, long maxBytes, string tooLargeMessage)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                using var output = new FileStream(
                    path, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.SequentialScan);
                long total = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        throw new InvalidOperationException(tooLargeMessage);
                    output.Write(buffer, 0, read);
                }
                return total;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
                return $"{bytes / 1024.0 / 1024 / 1024:F1} GB";
            if (bytes >= 1024L * 1024)
                return $"{bytes / 1024.0 / 1024:F1} MB";
            if (bytes >= 1024)
                return $"{bytes / 1024.0:F0} KB";
            return $"{bytes} B";
        }

        private static string HostOf(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.Host : url;

        private static void TryDelete(string path)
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

        private sealed class RangeUnsupportedException : Exception
        {
        }

        private sealed class ProbeResult
        {
            public int Index { get; init; }
            public bool Ok { get; init; }
            public double BytesPerSecond { get; init; }
        }

        private sealed class ProgressReporter
        {
            private readonly Action<DownloadProgress>? _callback;
            private readonly long? _total;
            private readonly Stopwatch _watch = Stopwatch.StartNew();
            private long _lastReportMs = -1000;
            private long _lastBytes;
            private double _speed;

            public ProgressReporter(Action<DownloadProgress>? callback, long? total)
            {
                _callback = callback;
                _total = total;
            }

            public void Report(long received, bool force = false)
            {
                if (_callback == null)
                    return;

                lock (this)
                {
                    long now = _watch.ElapsedMilliseconds;
                    if (!force && now - _lastReportMs < 120)
                        return;

                    if (_lastReportMs >= 0)
                    {
                        long elapsed = now - _lastReportMs;
                        if (elapsed > 0 && (!force || elapsed >= 100))
                        {
                            double instant = (received - _lastBytes) * 1000.0 / elapsed;
                            _speed = _speed <= 0 ? instant : (_speed * 0.7 + instant * 0.3);
                        }
                    }

                    _lastReportMs = now;
                    _lastBytes = received;
                    _callback(new DownloadProgress
                    {
                        BytesReceived = received,
                        TotalBytes = _total,
                        BytesPerSecond = Math.Max(0, _speed)
                    });
                }
            }
        }
    }
}
