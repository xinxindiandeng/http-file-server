using System;
using HFS.Bootstrapper.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace HFS.Bootstrapper.Controllers
{
    /// <summary>
    /// 认证 API：登录签发令牌、校验当前令牌。
    /// <para>
    /// 登录不再经过应用层的 Command/Handler：它只有"校验凭证、签发令牌"两步，
    /// 而凭证来自配置、令牌是 JWT——两者都是 Web/宿主侧的事实，放在这里才是最短路径。
    /// </para>
    /// <para>
    /// 三重防线，各管一段：
    /// 1) 接口限流（策略 login）——同一 IP 每 5 分钟 8 次，挡住脚本高速喷射；
    /// 2) 账号锁定（<see cref="LoginThrottle"/>）——同一账号连续失败 5 次锁 5 分钟，挡住慢速定向爆破；
    /// 3) 审计（<see cref="AuditLog"/>）——无论成败都留痕，"被尝试过"本身就是需要知道的事实。
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private static readonly string[] AdminRoles = { "Admin" };
        private static readonly string[] UserRoles = { "User" };

        private readonly AccountStore _accounts;
        private readonly PermissionService _permissions;
        private readonly JwtTokenService _tokens;
        private readonly LoginThrottle _throttle;
        private readonly AuditLog _audit;

        public AuthController(
            AccountStore accounts, PermissionService permissions, JwtTokenService tokens,
            LoginThrottle throttle, AuditLog audit)
        {
            _accounts = accounts;
            _permissions = permissions;
            _tokens = tokens;
            _throttle = throttle;
            _audit = audit;
        }

        private string? ClientIp => HttpContext.Connection.RemoteIpAddress?.ToString();

        /// <summary>
        /// 登录。加了限流：同一来源 IP 5 分钟内最多 8 次尝试，抑制口令爆破。
        /// </summary>
        [HttpPost("login")]
        [EnableRateLimiting(HfsWebHost.LoginRateLimitPolicy)]
        public IActionResult Login([FromBody] LoginRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
                return BadRequest(new { title = "用户名和密码不能为空", status = 400 });

            var username = request.Username.Trim();

            // 先看锁定状态：被锁的账号连口令校验都不做，避免"锁定期间继续消耗 CPU 做 PBKDF2"
            if (!_throttle.TryAcquire(username, ClientIp, out var retryAfter))
            {
                _audit.Write("login.locked", username, ClientIp, result: "denied",
                    detail: $"retryAfter={retryAfter}s");
                return Locked(retryAfter, "尝试次数过多，请稍后再试");
            }

            var account = _accounts.Verify(username, request.Password);
            if (account == null)
            {
                var (failures, locked, lockedFor) = _throttle.RecordFailure(username, ClientIp);

                _audit.Write("login.fail", username, ClientIp, result: "denied",
                    detail: locked ? $"locked {lockedFor.TotalMinutes:0}min" : $"failures={failures}");

                if (locked)
                    return Locked((int)lockedFor.TotalSeconds,
                        $"连续 {failures} 次口令错误，账号已锁定 {lockedFor.TotalMinutes:0} 分钟");

                // 统一文案，不区分"用户不存在"与"密码错误"
                return Unauthorized(new { title = "凭证无效", status = 401 });
            }

            _throttle.RecordSuccess(username, ClientIp);

            var issued = _tokens.CreateToken(
                account.Username, account.IsAdmin ? AdminRoles : UserRoles, account.PasswordVersion);

            _audit.Write("login.success", account.Username, ClientIp);

            return Ok(new
            {
                token = issued.Token,
                username = account.Username,
                isAdmin = account.IsAdmin,
                access = AccessParser.ToText(account.MaxAccess),
                rules = account.DescribeRules(),
                expiresAt = issued.ExpiresAt
            });
        }

        /// <summary>
        /// 校验当前令牌是否仍然有效。
        /// 前端启动时调用它来确认登录态，而不是"localStorage 里有字符串就算登录"。
        /// </summary>
        [HttpGet("me")]
        [Authorize]
        public IActionResult Me()
        {
            var account = _permissions.Resolve(User);

            return Ok(new
            {
                username = account.Username,
                authenticated = User.Identity?.IsAuthenticated ?? false,
                isAdmin = account.IsAdmin,
                // 规则能到达的最大权限，用于前端粗粒度地决定"要不要显示写操作入口"；
                // 精确到路径的判断由服务端逐请求负责，前端不做（也不该做安全判断）
                access = AccessParser.ToText(account.MaxAccess),
                // 规则原文：前端只用于展示"这个账号能看到哪些路径"，不作为安全依据
                rules = account.DescribeRules()
            });
        }

        private IActionResult Locked(int retryAfterSeconds, string title)
        {
            Response.Headers.RetryAfter = Math.Max(1, retryAfterSeconds).ToString();
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                title,
                status = 429,
                retryAfter = retryAfterSeconds
            });
        }
    }

    /// <summary>登录请求模型</summary>
    public class LoginRequest
    {
        public string Username { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;
    }
}
