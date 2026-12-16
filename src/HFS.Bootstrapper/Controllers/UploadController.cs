using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Core;
using HFS.Core.Streams;
using HFS.Core.Transfers;
using HFS.Core.Uploads;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 断点续传上传。
    /// <para>
    /// 四步：init（拿会话与已收字节数）→ append（按 offset 追加分片）→ complete（提交到目标路径）→
    /// cancel（放弃）。分片大小由客户端决定，服务端不关心——它只认 offset。
    /// </para>
    /// <para>
    /// 为什么不用 TUS：TUS 是通用协议，带一整套自定义头与 OPTIONS 协商；而这里只有一个客户端
    /// （本项目的页面）、一种语义（顺序追加）。实现协议的成本会全部落在调试上，收益是零。
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/upload")]
    public class UploadController : ControllerBase
    {
        private readonly UploadSessionStore _store;
        private readonly UploadScheduler _scheduler;
        private readonly UploadIndex _index;
        private readonly UploadJobQueue _jobs;
        private readonly FileSystemService _files;
        private readonly HfsOptions _options;
        private readonly PermissionService _permissions;
        private readonly AuditLog _audit;

        public UploadController(
            UploadSessionStore store, UploadScheduler scheduler, UploadIndex index, UploadJobQueue jobs,
            FileSystemService files, HfsOptions options, PermissionService permissions, AuditLog audit)
        {
            _store = store;
            _scheduler = scheduler;
            _index = index;
            _jobs = jobs;
            _files = files;
            _options = options;
            _permissions = permissions;
            _audit = audit;
        }

        private string Owner => _permissions.Resolve(User).Username;

        private string? ClientIp => HttpContext.Connection.RemoteIpAddress?.ToString();

        /// <summary>
        /// 开始或恢复一个上传。同一个文件（同路径同大小）重复 init 会拿到已有进度。
        /// <para>
        /// 带 <see cref="InitUploadRequest.Fingerprint"/> 且内容索引命中时走秒传：
        /// 服务端本地复制，客户端一个字节都不用传。
        /// </para>
        /// </summary>
        [HttpPost("init")]
        public async Task<IActionResult> Init([FromBody] InitUploadRequest? request, CancellationToken cancellationToken)
        {
            if (request == null) return BadRequest(new { title = "请求体为空", status = 400 });

            var basePath = string.IsNullOrWhiteSpace(request.Path) ? "/" : request.Path!;
            _permissions.Demand(User, basePath, Access.Write);

            if (request.Size < 0) return BadRequest(new { title = "size 不合法", status = 400 });

            if (_options.MaxUploadBytes > 0 && request.Size > _options.MaxUploadBytes)
                return StatusCode(StatusCodes.Status413PayloadTooLarge,
                    new { title = "文件超过允许的大小上限", status = 413, limit = _options.MaxUploadBytes });

            var safeName = FileNames.Sanitize(request.Name);
            if (safeName == null) return BadRequest(new { title = "文件名不合法", status = 400 });

            var targetPath = basePath.TrimEnd('/') + "/" + safeName;

            // 秒传：先看内容索引里有没有同内容的现成文件。命中失败（来源被删/无权限/复制出错）
            // 一律静默退回正常上传，客户端不需要理解"为什么这次没秒传"。
            if (FileFingerprint.IsValid(request.Fingerprint)
                && _index.TryFind(request.Fingerprint!, request.Size, out var sourcePath))
            {
                var instant = await TryInstantAsync(
                    request.Fingerprint!, sourcePath, targetPath, request.Size, cancellationToken);

                if (instant != null)
                {
                    _audit.Write("upload", Owner, ClientIp, targetPath,
                        detail: request.Size + " bytes (instant)");
                    return Ok(instant);
                }
            }

            var session = _store.Start(targetPath, request.Size, Owner);

            return Ok(new
            {
                id = session.Id,
                name = safeName,
                path = targetPath,
                offset = _store.CurrentLength(session),
                size = session.ExpectedSize,
                instant = false,
                chunkSize = _options.UploadChunkSize > 0 ? _options.UploadChunkSize : 8 * 1024 * 1024
            });
        }

        /// <summary>
        /// 尝试秒传：把已有内容复制到目标路径。返回 null 表示这次秒传不成立，调用方退回正常上传。
        /// </summary>
        private async Task<object?> TryInstantAsync(
            string fingerprint, string sourcePath, string targetPath, long size,
            CancellationToken cancellationToken)
        {
            // 没有来源的读权限就不给秒传：否则"知道哈希"就能把无权浏览的文件复制到自己的目录
            if ((_permissions.GetAccess(User, sourcePath) & Access.Read) != Access.Read) return null;

            if (!_files.ResolveTarget(sourcePath, out _, out var sourceFull)) return null;
            if (!_files.ResolveTarget(targetPath, out _, out var targetFull)) return null;

            var info = new FileInfo(sourceFull);
            if (!info.Exists || info.Length != size)
            {
                // 索引指向的文件已经不在（或被替换），摘掉条目，下次不会再白查一次
                _index.Forget(fingerprint);
                return null;
            }

            // 目标与来源是同一个文件：内容已经在那儿，直接用
            if (string.Equals(sourceFull, targetFull, StringComparison.OrdinalIgnoreCase))
            {
                _index.Remember(fingerprint, size, targetPath);
                return InstantResult(targetPath, size);
            }

            var temp = Path.Combine(_store.TempDirectory, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                await using (var from = new FileStream(sourceFull, FileMode.Open, FileAccess.Read,
                                 FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var to = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                                 FileShare.None, 64 * 1024, FileOptions.Asynchronous))
                {
                    await from.CopyToAsync(to, 64 * 1024, cancellationToken).ConfigureAwait(false);
                }

                await _files.CommitUploadAsync(targetPath, temp).ConfigureAwait(false);
                _index.Remember(fingerprint, size, targetPath);
                return InstantResult(targetPath, size);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 目标同名目录、来源文件被占用等：退回普通上传，而不是把一个 500 丢给客户端
                TryDelete(temp);
                return null;
            }
        }

        private static object InstantResult(string targetPath, long size) => new
        {
            instant = true,
            name = Path.GetFileName(targetPath),
            path = targetPath,
            offset = size,
            size,
            chunkSize = 0
        };

        private static void TryDelete(string path)
        {
            // 这里必须写全限定名：ControllerBase 也有 File(...) 方法，简单名会被它抢走
            try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        /// <summary>追加一片。偏移对不上时回 409 并带上服务端真实长度，客户端据此重同步。</summary>
        [HttpPut("{id}")]
        [RequestSizeLimit(long.MaxValue)]
        public async Task<IActionResult> Append(
            string id,
            [FromQuery] long offset,
            CancellationToken cancellationToken)
        {
            var session = _store.Find(id, Owner);
            if (session == null) return NotFound(new { title = "上传会话不存在或已过期", status = 404 });

            // 分片必须是原始字节流。客户端若漏设 Content-Type，MVC 会按表单把请求体提前读空，
            // 于是这里读到 0 字节却照样回 200 —— "上传成功但文件是空的"，比直接报错糟得多。
            var contentType = Request.ContentType;
            if (contentType == null
                || !contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status415UnsupportedMediaType,
                    new { title = "分片必须以 application/octet-stream 提交", status = 415 });
            }

            // 已收到的部分也要计入上限，否则"每次分片都小于上限"就能拼出任意大的文件
            var limit = _options.MaxUploadBytes;
            var remaining = 0L;
            if (limit > 0)
            {
                // 会话已经超过上限（例如管理员事后调小了上限）：直接拒绝，避免 remaining 变负后
                // 被 CopyAsync 当成"不限"继续写盘
                if (offset >= limit)
                    return StatusCode(StatusCodes.Status413PayloadTooLarge,
                        new { title = "文件超过允许的大小上限", status = 413, limit });

                remaining = limit - offset;
            }

            // 并发池：限额满了排队而不是直接断连接；排队超时/队列满才回 503
            var (status, ticket, retryAfter) = await _scheduler.AcquireAsync(
                Owner, session.TargetPath, session.ExpectedSize, ClientIp ?? string.Empty, cancellationToken);

            if (status != AcquireStatus.Started || ticket == null)
            {
                Response.Headers.RetryAfter = retryAfter.ToString();
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    title = status == AcquireStatus.TimedOut
                        ? "上传排队超时，请稍后重试"
                        : "当前上传任务过多，请稍后重试",
                    status = 503,
                    retryAfter,
                    reason = status == AcquireStatus.TimedOut ? "queue-timeout" : "too-many-transfers",
                    active = _scheduler.ActiveCount,
                    queued = _scheduler.QueuedCount,
                });
            }

            try
            {
                // 租约挂在包装流的 Dispose 上：请求体读完（或异常/断开）才归还槽位，
                // 顺带把"已上传字节 / 速度"记到监控里
                await using var body = new TrackedReadStream(
                    ThrottledStream.Wrap(Request.Body, _options.MaxUploadSpeed), ticket);
                var length = await _store.AppendAsync(session, offset, body, remaining, cancellationToken);
                return Ok(new { offset = length });
            }
            catch (UploadSessionClosedException)
            {
                return NotFound(new { title = "上传会话不存在或已过期", status = 404 });
            }
            catch (UploadOffsetMismatchException mismatch)
            {
                return Conflict(new
                {
                    title = "分片偏移与服务端进度不一致",
                    status = 409,
                    offset = mismatch.ExpectedOffset
                });
            }
            catch (InvalidOperationException e)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge,
                    new { title = e.Message, status = 413 });
            }
        }

        /// <summary>提交：校验长度后零拷贝改名到目标位置。</summary>
        [HttpPost("{id}/complete")]
        public async Task<IActionResult> Complete(string id, CancellationToken cancellationToken)
        {
            var session = _store.Find(id, Owner);
            if (session == null) return NotFound(new { title = "上传会话不存在或已过期", status = 404 });

            try
            {
                var length = _store.CurrentLength(session);
                await _store.FinishAsync(session, _files, cancellationToken);

                _audit.Write("upload", Owner, ClientIp, session.TargetPath, detail: length + " bytes (resumable)");

                // 收尾工作（指纹 / 内容索引）丢给后台队列，complete 立即返回
                string? jobId = null;
                if (_files.ResolveTarget(session.TargetPath, out _, out var fullPath))
                    jobId = _jobs.Enqueue(session.TargetPath, fullPath, length, Owner);

                return Ok(new
                {
                    name = Path.GetFileName(session.TargetPath),
                    path = session.TargetPath,
                    size = length,
                    job = jobId
                });
            }
            catch (UploadSessionClosedException)
            {
                return NotFound(new { title = "上传会话不存在或已过期", status = 404 });
            }
            catch (InvalidOperationException e)
            {
                // 长度不符 / 目标同名目录：提交失败时会话仍保留，客户端可重试或取消
                return Conflict(new { title = e.Message, status = 409 });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 不把内部路径放进响应：只说"提交失败"，让客户端重试
                return Conflict(new { title = "提交失败，请稍后重试（目标文件被占用或不可写）", status = 409 });
            }
        }

        /// <summary>放弃上传并删除临时文件</summary>
        [HttpDelete("{id}")]
        public IActionResult Cancel(string id)
        {
            var session = _store.Find(id, Owner);
            if (session == null) return NoContent();

            _store.Cancel(session);
            return NoContent();
        }

        /// <summary>查询一条上传收尾任务（complete 返回的 job 字段）。别人的任务一律 404，不泄露存在性。</summary>
        [HttpGet("jobs/{id}")]
        public IActionResult Job(string id)
        {
            var job = _jobs.Find(id);
            if (job == null) return NotFound(new { title = "任务不存在或已过期", status = 404 });
            if (!_permissions.Resolve(User).IsAdmin
                && !string.Equals(job.Owner, Owner, StringComparison.OrdinalIgnoreCase))
                return NotFound(new { title = "任务不存在或已过期", status = 404 });

            return Ok(new
            {
                id = job.Id,
                path = job.VirtualPath,
                size = job.Size,
                state = job.State.ToString().ToLowerInvariant(),
                fingerprint = job.Fingerprint,
                error = job.Error,
                enqueuedAt = job.EnqueuedAt,
                startedAt = job.StartedAt,
                finishedAt = job.FinishedAt
            });
        }

        /// <summary>队列概况 + 最近任务（普通用户只看自己的）</summary>
        [HttpGet("jobs")]
        public IActionResult Jobs([FromQuery] int limit = 20)
        {
            var admin = _permissions.Resolve(User).IsAdmin;
            var counts = _jobs.Counts;

            return Ok(new
            {
                pending = counts.Pending,
                running = counts.Running,
                completed = counts.Completed,
                failed = counts.Failed,
                dropped = counts.Dropped,
                items = _jobs.Recent(admin ? null : Owner, limit).Select(job => new
                {
                    id = job.Id,
                    path = job.VirtualPath,
                    size = job.Size,
                    state = job.State.ToString().ToLowerInvariant(),
                    enqueuedAt = job.EnqueuedAt,
                    finishedAt = job.FinishedAt
                })
            });
        }
    }

    /// <summary>开始上传的请求体</summary>
    public sealed class InitUploadRequest
    {
        /// <summary>目标目录（虚拟路径）</summary>
        public string? Path { get; set; }

        /// <summary>文件名（可带路径，服务端只取最后一段）</summary>
        public string? Name { get; set; }

        /// <summary>文件总字节数</summary>
        public long Size { get; set; }

        /// <summary>
        /// 客户端预先算好的内容指纹（见 <see cref="FileFingerprint"/>）。
        /// 命中索引即秒传；不传则走正常分片上传。
        /// </summary>
        public string? Fingerprint { get; set; }
    }
}
