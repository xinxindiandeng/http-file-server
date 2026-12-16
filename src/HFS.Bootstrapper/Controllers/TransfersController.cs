using System;
using System.Linq;
using HFS.Bootstrapper.Security;
using HFS.Core.Transfers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 正在进行的传输（下载）与排队情况。
    /// <para>
    /// 这是"多用户多文件并发"的可观测面：没有它，用户只会在"点下载没反应"时
    /// 反复刷新，而管理员看不到到底是磁盘满了、还是自己把并发配成了 1。
    /// </para>
    /// <para>
    /// 权限：管理员看全部；普通用户只能看到并取消**自己**的传输。
    /// 不按用户过滤的话，任何登录用户都能看到"谁在下载哪个文件"——那本身就是信息泄露。
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/transfers")]
    [Authorize]
    public class TransfersController : ControllerBase
    {
        private readonly DownloadScheduler _scheduler;
        private readonly UploadScheduler _uploads;
        private readonly PermissionService _permissions;
        private readonly AuditLog _audit;

        public TransfersController(
            DownloadScheduler scheduler, UploadScheduler uploads, PermissionService permissions, AuditLog audit)
        {
            _scheduler = scheduler;
            _uploads = uploads;
            _permissions = permissions;
            _audit = audit;
        }

        private string? ClientIp => HttpContext.Connection.RemoteIpAddress?.ToString();

        [HttpGet]
        public IActionResult Get()
        {
            var account = _permissions.Resolve(User);
            var snapshot = _scheduler.Snapshot();

            if (account.IsAdmin) return Ok(snapshot);

            // 普通用户：只保留自己的条目；排队列表同理
            snapshot.Active = snapshot.Active
                .Where(t => string.Equals(t.User, account.Username, StringComparison.OrdinalIgnoreCase))
                .ToList();
            snapshot.Waiting = snapshot.Waiting
                .Where(t => string.Equals(t.User, account.Username, StringComparison.OrdinalIgnoreCase))
                .ToList();
            snapshot.ActiveCount = snapshot.Active.Count;
            snapshot.QueuedCount = snapshot.Waiting.Count;
            return Ok(snapshot);
        }

        /// <summary>当前上传分片与排队情况（结构与下载一致；普通用户只看自己）</summary>
        [HttpGet("uploads")]
        public IActionResult GetUploads()
        {
            var account = _permissions.Resolve(User);
            var snapshot = _uploads.Snapshot();

            if (!account.IsAdmin)
            {
                snapshot.Active = snapshot.Active
                    .Where(t => string.Equals(t.User, account.Username, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                snapshot.Waiting = snapshot.Waiting
                    .Where(t => string.Equals(t.User, account.Username, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                snapshot.ActiveCount = snapshot.Active.Count;
                snapshot.QueuedCount = snapshot.Waiting.Count;
            }

            return Ok(snapshot);
        }

        /// <summary>
        /// 管理员传输指标：当前并发/排队 + 累计流量 + Top 热文件。
        /// <para>
        /// 这些数据决定"要不要上 P2P"：流量若集中在少数文件，P2P 才有意义；
        /// 若是海量冷文件，P2P 只会增加复杂度。普通用户无权查看全局下载分布。
        /// </para>
        /// </summary>
        [HttpGet("stats")]
        public IActionResult Stats()
        {
            if (!_permissions.Resolve(User).IsAdmin) return Forbid();

            var snapshot = _scheduler.Snapshot();
            var upload = _uploads.Snapshot();
            return Ok(new
            {
                active = snapshot.ActiveCount,
                queued = snapshot.QueuedCount,
                maxConcurrent = snapshot.MaxConcurrent,
                maxPerUser = snapshot.MaxPerUser,
                started = snapshot.Started,
                completed = snapshot.Completed,
                canceled = snapshot.Canceled,
                failed = snapshot.Failed,
                rejected = snapshot.Rejected,
                timedOut = snapshot.TimedOut,
                totalBytesPerSecond = snapshot.TotalBytesPerSecond,
                metrics = _scheduler.Metrics.Snapshot(10),
                uploads = new
                {
                    active = upload.ActiveCount,
                    queued = upload.QueuedCount,
                    maxConcurrent = upload.MaxConcurrent,
                    maxPerUser = upload.MaxPerUser,
                    started = upload.Started,
                    completed = upload.Completed,
                    canceled = upload.Canceled,
                    failed = upload.Failed,
                    rejected = upload.Rejected,
                    timedOut = upload.TimedOut,
                    totalBytesPerSecond = upload.TotalBytesPerSecond,
                    metrics = _uploads.Metrics.Snapshot(10),
                },
            });
        }

        /// <summary>取消一个正在进行的下载。别人的传输一律 404（与上传任务一致），不泄露存在性</summary>
        [HttpDelete("{id}")]
        public IActionResult Cancel(string id)
        {
            var account = _permissions.Resolve(User);
            var ticket = _scheduler.Find(id);
            if (ticket == null) return NotFound(new { title = "该传输已结束或不存在", status = 404 });

            if (!account.IsAdmin
                && !string.Equals(ticket.User, account.Username, StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(new { title = "该传输已结束或不存在", status = 404 });
            }

            _scheduler.TryCancel(id);
            _audit.Write("transfer.cancel", account.Username, ClientIp, ticket.Path,
                detail: ticket.Id + " " + ticket.Size + " bytes");

            return Ok(new { id, canceled = true });
        }
    }
}
