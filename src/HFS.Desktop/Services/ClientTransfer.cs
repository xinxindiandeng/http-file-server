using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HFS.Core.Uploads;

namespace HFS.Desktop.Services
{
    /// <summary>传输进度快照。用 struct 而不是每次 new 一个类，进度回调一秒能跑十几次。</summary>
    public readonly record struct TransferProgress(long Done, long Total, double BytesPerSecond);

    /// <summary>
    /// 客户端自己的上传/下载器。
    /// <para>
    /// 为什么不直接调 <c>FileSystemService</c> 读写磁盘：绕开 HTTP 就等于绕开权限校验、
    /// 限速、并发池和审计——"客户端下载"会变成一条管理员专用的后门，
    /// 而它本该和浏览器走同一条路。
    /// </para>
    /// <para>
    /// 断点续传两个方向都做了，因为这是文件服务器的基本期待：
    /// 下到 90% 断网还能接着下，而不是从头再来。
    /// </para>
    /// </summary>
    public sealed class ClientTransfer : IDisposable
    {
        private readonly HttpClient _http;

        public ClientTransfer()
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(5),
                // 连本机服务，但端口可能被改后重启；限制连接复用时间可避免拿到已失效的空闲连接
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };

            // 不设整体超时：大文件本来就要传很久，"超时"该由取消令牌表达
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        // ---------------------------------------------------------------- 下载

        /// <summary>
        /// 下载一个虚拟路径到本地目录，保留其相对目录结构（<c>/a/b.txt</c> → <c>root/a/b.txt</c>）。
        /// 返回最终落盘路径。
        /// </summary>
        public async Task<string> DownloadAsync(
            string baseUrl, string? token, string virtualPath, long expectedSize,
            string localRoot, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
        {
            var target = ResolveLocalPath(localRoot, virtualPath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            var existing = File.Exists(target) ? new FileInfo(target).Length : 0;
            if (expectedSize > 0 && existing == expectedSize)
            {
                // 已经下完的文件不重复下：清单里点两次"开始"是常见操作
                progress?.Report(new TransferProgress(existing, expectedSize, 0));
                return target;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(baseUrl, virtualPath, "download"));
            if (!string.IsNullOrEmpty(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            if (existing > 0)
                request.Headers.Range = new RangeHeaderValue(existing, null);

            using var response = await SendWithQueueRetryAsync(request, cancellationToken).ConfigureAwait(false);

            var append = response.StatusCode == HttpStatusCode.PartialContent && existing > 0;
            if (!append) existing = 0;

            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength is { } length
                ? length + existing
                : Math.Max(expectedSize, existing);

            var meter = new SpeedMeter();
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var sink = new FileStream(target, append ? FileMode.Append : FileMode.Create,
                             FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(81920);
                try
                {
                    var done = existing;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await sink.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        done += read;
                        meter.Add(read);
                        if (meter.ShouldReport())
                            progress?.Report(new TransferProgress(done, total, meter.BytesPerSecond));
                    }

                    progress?.Report(new TransferProgress(done, total, meter.BytesPerSecond));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            return target;
        }

        /// <summary>
        /// 服务端并发池满时返回 503 + Retry-After。这里等一会儿重试，而不是把
        /// "稍等就好"翻译成一次失败的下载——那正是用户最不理解的一种反馈。
        /// </summary>
        private async Task<HttpResponseMessage> SendWithQueueRetryAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const int maxAttempts = 6;

            for (var attempt = 1; ; attempt++)
            {
                // 同一个请求对象不能重发，重试必须克隆
                using var clone = Clone(request);
                var response = await _http.SendAsync(clone, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode != HttpStatusCode.ServiceUnavailable || attempt >= maxAttempts)
                    return response;

                var wait = response.Headers.RetryAfter?.Delta
                           ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null)
                           ?? TimeSpan.FromSeconds(2 * attempt);

                response.Dispose();

                if (wait > TimeSpan.FromSeconds(30)) wait = TimeSpan.FromSeconds(30);
                if (wait < TimeSpan.FromMilliseconds(200)) wait = TimeSpan.FromMilliseconds(200);

                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }

        private static HttpRequestMessage Clone(HttpRequestMessage request)
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri);
            if (request.Headers.Authorization != null)
                clone.Headers.Authorization = request.Headers.Authorization;
            if (request.Headers.Range != null)
                clone.Headers.Range = request.Headers.Range;
            return clone;
        }

        // ---------------------------------------------------------------- 上传

        /// <summary>
        /// 分片上传一个本地文件到虚拟目录。返回服务端确认的虚拟路径。
        /// 服务端是 init/append/complete 三段式，这里照它的节奏走，不自己造协议。
        /// </summary>
        public async Task<string> UploadAsync(
            string baseUrl, string? token, string localPath, string targetFolder,
            IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
        {
            var info = new FileInfo(localPath);
            var total = info.Length;

            // 先算指纹换秒传机会：只读头尾 512KB，命中则服务端本地复制，一个分片都不用发
            string? fingerprint = null;
            try
            {
                await using var probe = new FileStream(localPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 64 * 1024, useAsync: true);
                fingerprint = await FileFingerprint.ComputeAsync(probe, probe.Length, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 算不出来就走普通上传，不影响功能
            }

            var init = await PostAsync<InitResponse>(baseUrl, token, "api/upload/init",
                new { path = targetFolder, name = info.Name, size = total, fingerprint }, cancellationToken)
                .ConfigureAwait(false);

            if (init == null)
                throw new InvalidOperationException("服务端没有返回上传会话");

            if (init.instant)
            {
                progress?.Report(new TransferProgress(total, total, 0));
                return init.path ?? (targetFolder.TrimEnd('/') + "/" + info.Name);
            }

            if (init.id is not { Length: > 0 } sessionId)
                throw new InvalidOperationException("服务端没有返回上传会话");

            var chunkSize = init.chunkSize > 0 ? init.chunkSize : 8 * 1024 * 1024;
            var meter = new SpeedMeter();

            await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81920, useAsync: true);

            // 服务端可能已经收过一段（同一个文件重传），从它给的位置继续
            var offset = init.offset;
            if (offset > 0) stream.Seek(offset, SeekOrigin.Begin);

            var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                while (offset < total)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var want = (int)Math.Min(chunkSize, total - offset);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, want), cancellationToken)
                        .ConfigureAwait(false);
                    if (read <= 0) break;

                    var url = baseUrl.TrimEnd('/') + "/api/upload/" + Uri.EscapeDataString(sessionId)
                              + "?offset=" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture);

                    using var content = new ByteArrayContent(buffer, 0, read);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                    using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
                    if (!string.IsNullOrEmpty(token))
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                    using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

                    // 409 表示服务端进度不同步：拿它给的真实偏移重来，而不是整份作废
                    if (response.StatusCode == HttpStatusCode.Conflict)
                    {
                        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        var real = ReadOffset(body);
                        if (real >= 0 && real != offset)
                        {
                            offset = real;
                            stream.Seek(offset, SeekOrigin.Begin);
                            continue;
                        }
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        throw new InvalidOperationException(Describe(response.StatusCode) + " " + Trim(body));
                    }

                    var newOffset = ReadOffset(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    offset = newOffset >= 0 ? newOffset : offset + read;

                    meter.Add(read);
                    progress?.Report(new TransferProgress(offset, total, meter.BytesPerSecond));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            using var complete = new HttpRequestMessage(
                HttpMethod.Post,
                baseUrl.TrimEnd('/') + "/api/upload/" + Uri.EscapeDataString(sessionId) + "/complete");
            if (!string.IsNullOrEmpty(token))
                complete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var completed = await _http.SendAsync(complete, cancellationToken).ConfigureAwait(false);
            if (!completed.IsSuccessStatusCode)
            {
                var body = await completed.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("提交上传失败：" + Trim(body));
            }

            progress?.Report(new TransferProgress(total, total, 0));
            return init.path ?? (targetFolder.TrimEnd('/') + "/" + info.Name);
        }

        private async Task<T?> PostAsync<T>(
            string baseUrl, string? token, string path, object payload, CancellationToken cancellationToken)
            where T : class
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/" + path)
            {
                Content = JsonContent.Create(payload)
            };
            if (!string.IsNullOrEmpty(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException(Describe(response.StatusCode) + " " + Trim(body));
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        private static string Describe(HttpStatusCode status) => status switch
        {
            HttpStatusCode.Unauthorized => "需要登录（401）",
            HttpStatusCode.Forbidden => "当前账号没有该路径的权限（403）",
            HttpStatusCode.NotFound => "目标不存在（404）",
            HttpStatusCode.RequestEntityTooLarge => "文件超过服务端允许的大小（413）",
            HttpStatusCode.ServiceUnavailable => "服务端繁忙（503）",
            _ => "请求失败（" + (int)status + " " + status + "）"
        };

        private static string Trim(string body)
            => body.Length > 200 ? body[..200] + "…" : body;

        private static long ReadOffset(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("offset", out var node) && node.TryGetInt64(out var value)
                    ? value
                    : -1;
            }
            catch (JsonException)
            {
                return -1;
            }
        }

        private static string BuildUrl(string baseUrl, string virtualPath, string action)
            => baseUrl.TrimEnd('/') + "/api/filesystem/" + action + "?path=" + Uri.EscapeDataString(virtualPath);

        /// <summary>
        /// 虚拟路径 → 本地路径。必须校验落点仍在目标目录内：
        /// 服务端返回的路径理论上可信，但"理论上"不该是文件写入的边界。
        /// </summary>
        public static string ResolveLocalPath(string localRoot, string virtualPath)
        {
            var root = Path.GetFullPath(localRoot);
            var relative = virtualPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var combined = Path.GetFullPath(Path.Combine(root, relative));

            // 用 GetRelativePath 做包含判断，而不是 StartsWith(OrdinalIgnoreCase)：
            // Linux 区分大小写，前者会把 /root/A/x 误当成在 /root/a 内（写到目录外）
            var inside = Path.GetRelativePath(root, combined);
            if (inside == ".."
                || inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(inside))
            {
                throw new InvalidOperationException("目标路径越界：" + virtualPath);
            }

            return combined;
        }

        public void Dispose() => _http.Dispose();

        /// <summary>上传会话的 init 响应（只取用得到的字段）</summary>
        private sealed class InitResponse
        {
            public string? id { get; set; }
            public string? path { get; set; }
            public long offset { get; set; }
            public long size { get; set; }
            public int chunkSize { get; set; }

            /// <summary>true 表示服务端已用内容索引完成秒传，无需再传分片</summary>
            public bool instant { get; set; }
        }

        /// <summary>
        /// 速度采样：400 ms 一个窗口，配 EMA 平滑。
        /// 每读一块就算一次瞬时速度会剧烈跳动（网络本来就是一阵一阵的），
        /// 数字跳得比进度条还快，反而看不出"到底快不快"。
        /// </summary>
        private sealed class SpeedMeter
        {
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
            private long _windowBytes;
            private TimeSpan _windowStart;
            private double _smoothed;
            private TimeSpan _lastReport;

            public double BytesPerSecond => _smoothed;

            public void Add(int bytes)
            {
                _windowBytes += bytes;

                var now = _clock.Elapsed;
                var span = now - _windowStart;
                if (span < TimeSpan.FromMilliseconds(400)) return;

                var instant = _windowBytes / span.TotalSeconds;
                _smoothed = _smoothed <= 0 ? instant : _smoothed * 0.6 + instant * 0.4;

                _windowBytes = 0;
                _windowStart = now;
            }

            public bool ShouldReport()
            {
                var now = _clock.Elapsed;
                if (now - _lastReport < TimeSpan.FromMilliseconds(250)) return false;
                _lastReport = now;
                return true;
            }
        }
    }
}
