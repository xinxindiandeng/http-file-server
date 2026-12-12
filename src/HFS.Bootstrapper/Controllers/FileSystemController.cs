using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HFS.Bootstrapper.Security;
using HFS.Bootstrapper.Web;
using HFS.Core;
using HFS.Core.Dtos;
using HFS.Core.Streams;
using HFS.Core.Transfers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 文件系统 API。
    /// <para>
    /// 访问模型：浏览与下载按匿名访客的权限判断（默认只读，与上游 HFS 一致——分享就是为了给别人下载），
    /// 修改操作要求当前账号在该路径上有对应权限位。
    /// </para>
    /// <para>
    /// 直接调用 <see cref="FileSystemService"/>：这一层只做"HTTP 参数 ↔ 领域调用"的翻译，
    /// 中间再插 Query/Command/Handler 只是把同样的参数搬三遍。
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class FileSystemController : ControllerBase
    {
        private readonly FileSystemService _files;
        private readonly HfsOptions _options;
        private readonly PermissionService _permissions;
        private readonly AuditLog _audit;
        private readonly DownloadScheduler _downloads;

        public FileSystemController(
            FileSystemService files, HfsOptions options, PermissionService permissions, AuditLog audit,
            DownloadScheduler downloads)
        {
            _files = files;
            _options = options;
            _permissions = permissions;
            _audit = audit;
            _downloads = downloads;
        }

        private string Actor => _permissions.Resolve(User).Username;
        private string? ClientIp => HttpContext.Connection.RemoteIpAddress?.ToString();

        /// <summary>
        /// 目录清单。"path" 缺省即根目录——根目录只是"路径为 / 的目录"，
        /// 不再单独开一个 /root 接口（两套接口迟早出现行为差异，筛选参数就是这样丢过一次）。
        /// </summary>
        [HttpGet("folder")]
        public async Task<ActionResult<FolderDto>> GetFolder(
            [FromQuery] string path = "/",
            [FromQuery] string? sort = null,
            [FromQuery] bool desc = false,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 200,
            [FromQuery] string? filter = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path)) path = "/";

            // 允许"只有子目录权限"的账号逐级浏览；完全无关的路径仍由 Demand 抛出 401/403
            var account = _permissions.Resolve(User);
            if (!account.CanBrowse(path)) _permissions.Demand(User, path, Access.Read);

            var options = new ListOptions
            {
                Sort = ParseSort(sort),
                Descending = desc,
                Page = page,
                PageSize = pageSize,
                Filter = filter
            };

            var result = await _files.ListAsync(path, options, cancellationToken);
            if (result == null) return NotFound(new { title = "目录不存在", status = 404 });
            return Ok(Filter(result, account));
        }

        /// <summary>
        /// 按账号过滤目录项：同一份磁盘内容，不同用户看到的清单不同。
        /// <para>
        /// ponytail: 过滤发生在分页之后，所以一页里被隐藏的项不会由后面的项补上。
        /// 对受限账号来说单页密度会更低；要做"过滤后分页"得把权限判断下推到 FileSystemService，
        /// 那是另一层改动，等真有大目录 + 细粒度权限的诉求再升级。
        /// </para>
        /// </summary>
        private static FolderDto Filter(FolderDto folder, Account account)
        {
            if (account.IsAdmin) return folder;

            var visible = folder.Children
                .Where(child => account.CanSee(child.VirtualPath, child.IsFolder))
                .ToList();

            if (visible.Count == folder.Children.Count) return folder;

            return new FolderDto
            {
                Name = folder.Name,
                VirtualPath = folder.VirtualPath,
                Children = visible,
                Total = visible.Count,
                Page = folder.Page,
                PageSize = folder.PageSize
            };
        }

        private static NodeSort ParseSort(string? sort) => sort?.Trim().ToLowerInvariant() switch
        {
            "size" => NodeSort.Size,
            "modified" or "mtime" or "date" => NodeSort.Modified,
            _ => NodeSort.Name
        };

        /// <summary>
        /// 下载文件。支持 Range（断点续传 / 视频拖动）。
        /// <para>
        /// 必须显式声明 [HttpHead]：MVC 不会把 HEAD 隐式路由到 [HttpGet] 动作，
        /// 实测 HEAD 请求会穿透到 SPA 回退并拿到 404 —— 而下载器与播放器普遍
        /// 先用 HEAD 探大小/类型，探不到就放弃下载。
        /// </para>
        /// </summary>
        [HttpGet("download")]
        [HttpHead("download")]
        public async Task<IActionResult> Download([FromQuery] string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path)) return BadRequest(new { title = "缺少 path 参数", status = 400 });
            _permissions.Demand(User, path, Access.Read);

            var content = await _files.OpenReadAsync(path, cancellationToken);
            if (content == null) return NotFound(new { title = "文件不存在", status = 404 });

            try
            {
                // 由框架负责 Dispose（FileStreamResult 的 executor 会释放流）
                Response.Headers.CacheControl = "private, max-age=0, must-revalidate";

                long size;
                try
                {
                    size = content.Stream.CanSeek ? content.Stream.Length : 0;
                }
                catch (IOException)
                {
                    // 长度拿不到就按 0 上报，进度显示会退化成"只显示已传"，不影响传输
                    size = 0;
                }

                var etag = ConditionalRequest.BuildETag(size, content.LastModified);
                Response.Headers.ETag = etag;
                Response.Headers.LastModified = content.LastModified.ToUniversalTime().ToString("R");

                // 条件命中直接 304：重复下载不再重传，也不占用下载并发名额
                if (ConditionalRequest.IsNotModified(
                        Request.Headers.IfNoneMatch.ToString(),
                        Request.Headers.IfModifiedSince.ToString(),
                        etag, content.LastModified))
                {
                    content.Dispose();
                    return StatusCode(StatusCodes.Status304NotModified);
                }

                // 只有"安全类型"才允许 inline 展示；HTML/SVG/JS 强制下载，
                // 否则用户上传的页面会在共享域下执行，等于给存储型 XSS 开门
                var inline = _options.ServeHtmlInline || MimeTypes.IsInlineSafe(content.ContentType);

                var disposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
                disposition.SetHttpFileName(content.FileName);   // 非 ASCII 文件名按 RFC 5987 编码
                Response.Headers.ContentDisposition = disposition.ToString();

                // 限速包在流上而不是在外面循环拷贝：这样 Range 的分段定位仍由框架处理，
                // 限速只关心"每秒进了多少字节"
                var rate = _options.MaxDownloadSpeed;

                // HEAD 只探元信息，不进并发池：下载器与播放器普遍"先 HEAD 再 GET"，
                // 把 HEAD 也算进并发会让同一个文件凭空吃掉两个配额，而 HEAD 一个字节都不传
                if (HttpMethods.IsHead(Request.Method))
                {
                    var probe = new TrackedReadStream(ThrottledStream.Wrap(content.Stream, rate), ticket: null);
                    return File(probe, content.ContentType, enableRangeProcessing: true);
                }

                var (status, ticket, retryAfter) = await _downloads.AcquireAsync(
                    Actor, path, size, ClientIp ?? string.Empty, cancellationToken).ConfigureAwait(false);

                if (status != AcquireStatus.Started || ticket == null)
                {
                    // 没拿到槽位，就没有任何人会去 Dispose 这条文件流：不还回去的话，
                    // 高峰期持续 503 会一直攒文件句柄，直到 GC 才释放。
                    content.Dispose();

                    // 503 + Retry-After 而不是直接断连接：断连接在浏览器里表现为"下载失败"，
                    // 而排队超限只是"暂时忙"，客户端据此退避重试才是对的
                    Response.Headers.RetryAfter = retryAfter.ToString();
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                    {
                        title = status == AcquireStatus.TimedOut
                            ? "下载排队超时，请稍后重试"
                            : "当前下载任务过多，请稍后重试",
                        status = 503,
                        retryAfter,
                        reason = status == AcquireStatus.TimedOut ? "queue-timeout" : "too-many-transfers",
                        active = _downloads.ActiveCount,
                        queued = _downloads.QueuedCount,
                    });
                }

                // 租约挂在流上：action 返回之后框架才真正写字节，释放必须发生在流 Dispose 时
                Response.Headers["X-HFS-Transfer"] = ticket.Id;
                var stream = new TrackedReadStream(ThrottledStream.Wrap(content.Stream, rate), ticket);

                return File(stream, content.ContentType, enableRangeProcessing: true);
            }
            catch
            {
                // 走到这里的都是"还没把流交给框架"的异常，句柄必须还回去
                content.Dispose();
                throw;
            }
        }

        /// <summary>把文件或文件夹打包成 ZIP 流式下载（打包细节见 <see cref="ZipStreamResponder"/>）。</summary>
        [HttpGet("zip")]
        public async Task<IActionResult> Zip([FromQuery] string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path)) return BadRequest(new { title = "缺少 path 参数", status = 400 });
            _permissions.Demand(User, path, Access.Read);

            if (!await ZipStreamResponder.WriteAsync(Response, _files, path, cancellationToken))
                return NotFound(new { title = "路径不存在或为空", status = 404 });

            return new EmptyResult();
        }

        /// <summary>上传文件（需要目标目录的写权限）</summary>
        [HttpPost("upload")]
        [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
        public async Task<IActionResult> Upload(
            [FromForm] IFormFile? file,
            [FromForm] string path = "/",
            CancellationToken cancellationToken = default)
        {
            var basePath = string.IsNullOrWhiteSpace(path) ? "/" : path;
            _permissions.Demand(User, basePath, Access.Write);

            if (file == null || file.Length == 0)
                return BadRequest(new { title = "未收到文件内容", status = 400 });

            if (_options.MaxUploadBytes > 0 && file.Length > _options.MaxUploadBytes)
                return StatusCode(StatusCodes.Status413PayloadTooLarge,
                    new { title = "文件超过允许的大小上限", status = 413, limit = _options.MaxUploadBytes });

            var safeName = FileNames.Sanitize(file.FileName);
            if (safeName == null)
                return BadRequest(new { title = "文件名不合法", status = 400 });

            var targetPath = basePath.TrimEnd('/') + "/" + safeName;

            await using var raw = file.OpenReadStream();
            var stream = ThrottledStream.Wrap(raw, _options.MaxUploadSpeed);
            await _files.SaveFileAsync(targetPath, stream, cancellationToken);

            _audit.Write("upload", Actor, ClientIp, targetPath, detail: file.Length + " bytes");

            return Ok(new { name = safeName, path = targetPath, size = file.Length });
        }

        /// <summary>删除文件或文件夹（需要删除权限）</summary>
        [HttpDelete]
        public async Task<IActionResult> Delete([FromQuery] string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path)) return BadRequest(new { title = "缺少 path 参数", status = 400 });
            _permissions.Demand(User, path, Access.Delete);

            await _files.DeleteAsync(path, cancellationToken);
            _audit.Write("delete", Actor, ClientIp, path);
            return NoContent();
        }

        /// <summary>创建文件夹（需要写权限）</summary>
        [HttpPost("mkdir")]
        public async Task<IActionResult> CreateFolder([FromQuery] string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path)) return BadRequest(new { title = "缺少 path 参数", status = 400 });
            _permissions.Demand(User, ParentOf(path), Access.Write);

            var problem = FileNames.ValidateNewName(path.TrimEnd('/').Split('/').LastOrDefault());
            if (problem != null) return BadRequest(new { title = problem, status = 400 });

            await _files.CreateFolderAsync(path, cancellationToken);
            _audit.Write("mkdir", Actor, ClientIp, path);
            return NoContent();
        }

        /// <summary>重命名（需要写权限）</summary>
        [HttpPost("rename")]
        public async Task<IActionResult> Rename(
            [FromQuery] string path,
            [FromQuery] string newName,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path)) return BadRequest(new { title = "缺少 path 参数", status = 400 });
            if (string.IsNullOrWhiteSpace(newName)) return BadRequest(new { title = "缺少 newName 参数", status = 400 });

            _permissions.Demand(User, path, Access.Write);

            var problem = FileNames.ValidateNewName(newName);
            if (problem != null) return BadRequest(new { title = problem, status = 400 });

            await _files.RenameAsync(path, newName, cancellationToken);
            _audit.Write("rename", Actor, ClientIp, path, detail: newName);
            return NoContent();
        }

        /// <summary>移动 / 剪切到另一个目录（源与目标都需要写权限）</summary>
        [HttpPost("move")]
        public async Task<IActionResult> Move(
            [FromQuery] string from,
            [FromQuery] string to,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                return BadRequest(new { title = "缺少 from / to 参数", status = 400 });

            _permissions.Demand(User, from, Access.Write);
            _permissions.Demand(User, ParentOf(to), Access.Write);

            await _files.MoveAsync(from, to, cancellationToken);
            _audit.Write("move", Actor, ClientIp, from, detail: "→ " + to);
            return NoContent();
        }

        /// <summary>递归搜索（需要对搜索起点有读权限）</summary>
        [HttpGet("search")]
        public async Task<ActionResult<System.Collections.Generic.IReadOnlyList<NodeDto>>> Search(
            [FromQuery] string pattern,
            [FromQuery] string? path,
            [FromQuery] int limit = 0,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return BadRequest(new { title = "缺少 pattern 参数", status = 400 });

            if (pattern.Length > 100)
                return BadRequest(new { title = "搜索关键词过长", status = 400 });

            var account = _permissions.Resolve(User);
            var start = path ?? "/";
            if (!account.CanBrowse(start)) _permissions.Demand(User, start, Access.Read);

            var result = await _files.SearchAsync(
                pattern, path, limit > 0 ? limit : _options.SearchLimit, cancellationToken);

            // 搜索结果同样按权限裁剪：起点可读不代表它下面的每个子目录都可读
            var visible = account.IsAdmin
                ? result
                : result.Where(node => account.CanSee(node.VirtualPath, node.IsFolder)).ToList();

            return Ok(visible);
        }

        private static string ParentOf(string path)
        {
            var trimmed = (path ?? "/").TrimEnd('/');
            if (trimmed.Length == 0) return "/";
            var index = trimmed.LastIndexOf('/');
            return index <= 0 ? "/" : trimmed[..index];
        }
    }
}
